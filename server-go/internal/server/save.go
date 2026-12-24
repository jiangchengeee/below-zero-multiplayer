package server

import (
	"encoding/base64"
	"log"
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
)

// 存档传输（M4.5）
//
// 流程：
//
//	房主：SAVE_BEGIN → SAVE_FILE × N → SAVE_CHUNK × M → SAVE_END
//	服务器把 blob 攒在内存里，验大小，然后广播 SAVE_READY
//	加入的人：SAVE_REQ 要清单 → SAVE_GET 分批要数据
//
// 为什么让"房主传到服务器、别人从服务器下"而不是房主直连发：
//   - 谁什么时候加入都能拿到
//   - 房主掉线了存档还在
//   - 客户端之间不用打洞（NAT 之类的麻烦全免）

// 每块 4KB（base64 之后约 5.4KB 一行）
const saveChunkSize = 16384   // 4K→16K：消息数少 4 倍，KCP/文本协议开销大减

// 单存档上限 64MB（现在这个存档 9.6MB，留点余量）
const maxSaveSize = 64 * 1024 * 1024

// 一次 SAVE_GET 最多要多少块（防止一次塞爆发送队列）
const maxSaveGetCount = 256

type saveFile struct {
	Path string
	Size int
}

type roomSave struct {
	total int
	files []saveFile
	blob  []byte
	ready bool
}

// saveFor 拿到（没有就建一个）某个房间的存档槽。
func (s *Server) saveFor(roomID string) *roomSave {
	s.saveMu.Lock()
	defer s.saveMu.Unlock()
	sv := s.saves[roomID]
	if sv == nil {
		sv = &roomSave{}
		s.saves[roomID] = sv
	}
	return sv
}

// dropSave 房间没了就把存档也删了（不然一直占内存）。
func (s *Server) dropSave(roomID string) {
	s.saveMu.Lock()
	delete(s.saves, roomID)
	s.saveMu.Unlock()
}

// notifySave 房间里有现成存档的话，告诉刚进来的人（他自己决定下不下）。
func (s *Server) notifySave(r *room.Room, c *hub.Client) {
	s.saveMu.Lock()
	sv := s.saves[r.ID]
	ready := sv != nil && sv.ready
	total, count := 0, 0
	if ready {
		total, count = sv.total, len(sv.files)
	}
	s.saveMu.Unlock()

	if ready {
		c.SendMessage(proto.Build(proto.TypeSaveReady,
			strconv.Itoa(total), strconv.Itoa(count)))
	}
}

// ---------------- 房主上传 ----------------

func (s *Server) handleSaveBegin(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) {
		return
	}

	total, err := msg.IntArg(0)
	if err != nil || total <= 0 || total > maxSaveSize {
		c.SendMessage(proto.Build(proto.TypeError, "Save file is too large to transfer"))
		return
	}
	count, _ := msg.IntArg(1)

	s.saveMu.Lock()
	s.saves[r.ID] = &roomSave{
		total: total,
		files: make([]saveFile, 0, count),
		blob:  make([]byte, 0, total),
	}
	s.saveMu.Unlock()

	log.Printf("[存档] %s 开始上传：%d 字节 / %d 个文件（房间 %s）", c.Name, total, count, r.ID)
}

func (s *Server) handleSaveFile(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) {
		return
	}

	size, _ := msg.IntArg(1)
	sv := s.saveFor(r.ID)

	s.saveMu.Lock()
	sv.files = append(sv.files, saveFile{Path: msg.Arg(0), Size: size})
	s.saveMu.Unlock()
}

func (s *Server) handleSaveChunk(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) {
		return
	}

	raw, err := base64.RawURLEncoding.DecodeString(msg.Arg(1))
	if err != nil {
		return
	}

	sv := s.saveFor(r.ID)

	s.saveMu.Lock()
	if len(sv.blob)+len(raw) <= maxSaveSize {
		sv.blob = append(sv.blob, raw...)
	}
	s.saveMu.Unlock()
}

func (s *Server) handleSaveEnd(c *hub.Client) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) {
		return
	}
	sv := s.saveFor(r.ID)

	s.saveMu.Lock()
	got := len(sv.blob)
	ok := got == sv.total && sv.total > 0
	if ok {
		sv.ready = true
	}
	total, count := sv.total, len(sv.files)
	s.saveMu.Unlock()

	if !ok {
		log.Printf("[存档] %s 上传失败：收到 %d 字节，应该 %d", c.Name, got, total)
		c.SendMessage(proto.Build(proto.TypeError, "Save size mismatch, upload failed"))
		return
	}

	log.Printf("[存档] 上传完成：%d 字节 / %d 个文件（房间 %s）", total, count, r.ID)
	r.Broadcast(proto.Build(proto.TypeSaveReady,
		strconv.Itoa(total), strconv.Itoa(count)), 0)
	// 上传完 → 这个房间现在可以出现在大厅列表里了，让所有人刷新一下大厅
	s.hub.Broadcast(nil, proto.Build(proto.TypeRoomsChanged))
}

// ---------------- 其他成员下载 ----------------

func (s *Server) handleSaveReq(c *hub.Client) {
	r := c.Room
	if r == nil {
		return
	}

	s.saveMu.Lock()
	sv := s.saves[r.ID]
	ready := sv != nil && sv.ready
	total, count := 0, 0
	files := []saveFile{}
	if ready {
		total, count = sv.total, len(sv.files)
		files = append(files, sv.files...)
	}
	s.saveMu.Unlock()

	if !ready {
		c.SendMessage(proto.Build(proto.TypeError, "The host has not finished uploading the save"))
		return
	}

	c.SendMessage(proto.Build(proto.TypeSaveInfo,
		strconv.Itoa(total), strconv.Itoa(count)))
	for _, f := range files {
		c.SendMessage(proto.Build(proto.TypeSaveFile, f.Path, strconv.Itoa(f.Size)))
	}
}

func (s *Server) handleSaveGet(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil {
		return
	}

	start, err := msg.IntArg(0)
	count, _ := msg.IntArg(1)
	if err != nil || start < 0 || count <= 0 {
		return
	}
	if count > maxSaveGetCount {
		count = maxSaveGetCount
	}

	s.saveMu.Lock()
	sv := s.saves[r.ID]
	var blob []byte
	if sv != nil {
		blob = sv.blob
	}
	s.saveMu.Unlock()

	if blob == nil {
		return
	}

	totalChunks := (len(blob) + saveChunkSize - 1) / saveChunkSize
	for i := start; i < start+count && i < totalChunks; i++ {
		from := i * saveChunkSize
		to := from + saveChunkSize
		if to > len(blob) {
			to = len(blob)
		}
		c.SendMessage(proto.Build(proto.TypeSaveChunk, strconv.Itoa(i),
			base64.RawURLEncoding.EncodeToString(blob[from:to])))
	}
}
