// Package server 把"连接、房间、协议"三样东西接到一起。
//
// 一个连接从连上到断开，会依次经过：
//
//	连上 → HELLO 报名字（拿 playerId） → 建房/加入 → 房间内收发
//
// 每个连接一个 goroutine，串行处理它发来的消息，
// 所以对"自己这个客户端"的字段（PlayerID/Name/Room）读写不需要加锁。
package server

import (
	"bytes"
	cryptorand "crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log"
	"math"
	"math/rand"
	"net"
	"net/url"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/transport"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldlease"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldsim"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

// 房间 id 用的字符：去掉了容易看错的 0/O/1/I。
const roomIDChars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"

// newRoomID 生成一个没被占用的房间 id（默认 4 位短码，碰撞多了加长）。
func (s *Server) newRoomID() string {
	for attempt := 0; attempt < 500; attempt++ {
		n := 4
		if attempt >= 200 {
			n = 6
		}
		b := make([]byte, n)
		for i := 0; i < n; i++ {
			b[i] = roomIDChars[rand.Intn(len(roomIDChars))]
		}
		id := string(b)
		if _, exists := s.reg.Get(id); !exists {
			return id
		}
	}
	return fmt.Sprintf("R%d", time.Now().UnixNano()%1000000)
}

// 房间人数上限的允许范围。
const (
	minPlayers = 2
	maxPlayers = 4
)

// Server 是整台服务器的状态。
type Server struct {
	hub     *hub.Hub
	reg     *room.Registry
	verbose bool

	mu           sync.Mutex
	nextPlayerID int
	clients      map[int]*hub.Client // playerID → 连接（解散房间时要挨个通知）
	// Live durable deltas are suppressed until the recipient has sent INWORLD.
	// At that point one current materialized catch-up is sent instead of
	// replaying an unbounded or lossy history of partial deltas.
	inWorld map[*hub.Client]bool

	// 存档传输：roomID → 房主上传的存档（内存里）
	saveMu sync.Mutex
	saves  map[string]*roomSave

	// UDP ingestion never waits for world transactions. The drain worker
	// revalidates session membership and ownership under dispatchMu.
	motion     motionInbox
	dispatchMu sync.Mutex

	// 容器快照事务期间暂存的增量：roomID → 快照屏障。
	// 受 dispatchMu 保护，不另加锁。
	mutationOrder  uint64
	containerSyncs map[string]*containerSyncState
	energySyncs    map[string]*containerSyncState

	worlds           *worldmanager.Manager
	worldImportsMu   sync.Mutex
	worldImports     map[string]*worldImportState
	worldDownloadsMu sync.Mutex
	worldDownloads   map[string]*worldDownloadTicket
	worldRuntime     *worldRuntime
	worldPersistence *worldPersistence
	worldLeases      *worldlease.Registry
	worldSimulations *worldsim.Registry
	stopping         bool
}

func (s *Server) SetWorldManager(manager *worldmanager.Manager) {
	s.worlds = manager
	if manager != nil {
		s.worldPersistence = newWorldPersistence(manager, s.worldLeases)
	} else {
		s.worldPersistence = nil
	}
}

func New(verbose bool) *Server {
	srv := &Server{
		hub:              hub.New(),
		reg:              room.NewRegistry(),
		verbose:          verbose,
		clients:          make(map[int]*hub.Client),
		inWorld:          make(map[*hub.Client]bool),
		saves:            make(map[string]*roomSave),
		containerSyncs:   make(map[string]*containerSyncState),
		energySyncs:      make(map[string]*containerSyncState),
		worldImports:     make(map[string]*worldImportState),
		worldDownloads:   make(map[string]*worldDownloadTicket),
		worldLeases:      worldlease.New(),
		worldSimulations: worldsim.New(),
	}
	srv.worldRuntime = newWorldRuntime(srv.reg)
	return srv
}

type worldImportState struct {
	worldID string
	actor   identity.ID
	total   int
	files   []world.BaseFile
	count   int
	token   string
	blob    []byte
	created time.Time
	client  *hub.Client
}

type worldDownloadTicket struct {
	worldID string
	actor   identity.ID
	created time.Time
}

const maxBufferedContainerMessages = 512

type containerSyncState struct {
	generation      string
	hostID          int
	snapshot        []syncSnapshotMessage
	buffered        [][]byte
	worldMutations  []bufferedContainerMutation
	energyMutations []bufferedContainerMutation
}

type syncSnapshotMessage struct {
	Data   []byte
	Entity string
	Index  int
}

// HandleConn 处理一个连接的整个生命周期。
func (s *Server) HandleConn(conn transport.Conn) {
	c := s.hub.Add(conn)
	remote := conn.RemoteAddr().String()
	log.Printf("[连接] %s（连接编号 %d）", remote, c.ID)

	defer func() {
		// HandleRaw runs in the KCP reader goroutine and reads c.Room/PlayerID.
		// Use the same lock as dispatch so disconnect cleanup cannot race it.
		s.dispatchMu.Lock()
		s.cleanup(c)
		s.dispatchMu.Unlock()
		log.Printf("[断开] %s（还剩 %d 个连接）", remote, s.hub.Count())
	}()

	inWorld := false
	for {
		raw, err := transport.ReadSessionMessage(conn, inWorld)
		if err != nil {
			if err != io.EOF {
				log.Printf("[错误] %s: %v", remote, err)
			}
			return
		}
		// 存档走 TCP 专用连接（KCP/UDP 在这条线路上只有 ~0.07MB/s，TCP 实测 0.66MB/s）。
		// 第一条消息是 SAVE_TCP <roomId> → 把 blob 切成 SDATA <idx> <b64> 行发过去，发完关连接。
		if strings.HasPrefix(string(raw), "SAVE_TCP ") {
			s.serveSaveTCP(conn, strings.TrimSpace(string(raw)[len("SAVE_TCP "):]))
			return
		}
		// 房主上传 blob：同样走 TCP（KCP/UDP 被 QoS 限到 ~0.07MB/s）。首条 SAVE_UP_TCP <roomId> <total>
		if strings.HasPrefix(string(raw), "SAVE_UP_TCP ") {
			s.serveSaveUpTCP(conn, strings.TrimSpace(string(raw)[len("SAVE_UP_TCP "):]))
			return
		}
		if strings.HasPrefix(string(raw), "WORLD_UP_TCP ") {
			s.serveWorldUpTCP(conn, strings.TrimSpace(string(raw)[len("WORLD_UP_TCP "):]))
			return
		}
		if strings.HasPrefix(string(raw), "WORLD_DOWN_TCP ") {
			s.serveWorldDownTCP(conn, strings.TrimSpace(string(raw)[len("WORLD_DOWN_TCP "):]))
			return
		}
		s.dispatchMu.Lock()
		start := time.Now()
		s.dispatch(c, string(raw))
		inWorld = c.Room != nil && s.inWorld[c]
		s.dispatchMu.Unlock()
		if elapsed := time.Since(start); elapsed >= 50*time.Millisecond {
			log.Printf("[dispatch] bytes=%d elapsed=%v", len(raw), elapsed)
		}
	}
}

// serveSaveTCP：专门给存档下载的 TCP 连接（不注册成玩家，只发数据然后断开）。
func (s *Server) serveSaveTCP(conn transport.Conn, roomID string) {
	s.saveMu.Lock()
	sv := s.saves[roomID]
	var blob []byte
	if sv != nil {
		blob = sv.blob
	}
	s.saveMu.Unlock()
	if blob == nil {
		return
	}
	log.Printf("[存档] %s 走 TCP 下载 %d 字节（房间 %s）", conn.RemoteAddr(), len(blob), roomID)
	// 出网是“按流量计费”的，但限速只影响快慢、不减少流量。
	// 为了不一下子跑满 100Mbps（心疼钱包 + 别把别人挤下线），给个可调上限，默认 2MB/s，10MB ≈ 5 秒。
	// 想改：/etc/systemd/system/bzm-server.service 里加 Environment=BZM_SAVE_LIMIT_MBPS=1
	limitBps := 2 * 1048576.0
	if v := os.Getenv("BZM_SAVE_LIMIT_MBPS"); v != "" {
		if f, err := strconv.ParseFloat(v, 64); err == nil && f > 0 {
			limitBps = f * 1048576
		}
	}
	startAt := time.Now()
	sentBytes := 0
	for i := 0; i*saveChunkSize < len(blob); i++ {
		from := i * saveChunkSize
		to := from + saveChunkSize
		if to > len(blob) {
			to = len(blob)
		}
		msg := proto.Build("SDATA", strconv.Itoa(i), base64.RawURLEncoding.EncodeToString(blob[from:to]))
		if err := conn.WriteMessage(msg); err != nil {
			return
		}
		sentBytes += saveChunkSize
		// 限速：按已经发出去的字节数算应该花多久，超了就把差值 sleep 掉
		wantElapsed := time.Duration(float64(sentBytes) / limitBps * float64(time.Second))
		if d := wantElapsed - time.Since(startAt); d > 0 {
			time.Sleep(d)
		}
	}
	_ = conn.WriteMessage(proto.Build("SDATA_END"))
}

// serveSaveUpTCP：房主上传 blob 的 TCP 专用连接。
// 先等 KCP 上的 SAVE_BEGIN/SAVE_FILE 把房间存档记录建好；然后按 UDATA <idx> <b64> 行收，
// 收满 total 就置 ready 并广播 SAVE_READY（和 handleSaveEnd 一样的收尾）。
func (s *Server) serveSaveUpTCP(conn transport.Conn, rest string) {
	fields := strings.Fields(rest)
	if len(fields) < 2 {
		return
	}
	roomID := fields[0]
	total, _ := strconv.Atoi(fields[1])

	// SAVE_BEGIN 走的是 KCP 通道，可能晚几十毫秒才到 → 等一下
	var sv *roomSave
	for i := 0; i < 600; i++ { // 最多等 ~3 秒（60x50ms）
		s.saveMu.Lock()
		sv = s.saves[roomID]
		s.saveMu.Unlock()
		if sv != nil {
			break
		}
		time.Sleep(50 * time.Millisecond)
	}
	if sv == nil || total != sv.total {
		return
	}

	for {
		raw, err := conn.ReadMessage()
		if err != nil {
			return
		}
		line := string(raw)
		if line == "UDATA_END" {
			break
		}
		if !strings.HasPrefix(line, "UDATA ") {
			continue
		}
		rest2 := line[len("UDATA "):]
		sp := strings.IndexByte(rest2, ' ')
		if sp < 0 {
			continue
		}
		data, err := base64.RawURLEncoding.DecodeString(rest2[sp+1:])
		if err != nil {
			continue
		}
		s.saveMu.Lock()
		if len(sv.blob)+len(data) <= maxSaveSize {
			sv.blob = append(sv.blob, data...)
		}
		s.saveMu.Unlock()
	}

	s.saveMu.Lock()
	got := len(sv.blob)
	ok := got == sv.total && sv.total > 0
	if ok {
		sv.ready = true
	}
	total2, count := sv.total, len(sv.files)
	s.saveMu.Unlock()

	if !ok {
		log.Printf("[存档] TCP 上传失败：收到 %d 字节，应该 %d（房间 %s）", got, total2, roomID)
		return
	}
	log.Printf("[存档] 上传完成(TCP)：%d 字节 / %d 个文件（房间 %s）", total2, count, roomID)
	if r, ok2 := s.reg.Get(roomID); ok2 {
		r.Broadcast(proto.Build(proto.TypeSaveReady,
			strconv.Itoa(total2), strconv.Itoa(count)), 0)
	}
	s.hub.Broadcast(nil, proto.Build(proto.TypeRoomsChanged))
}

// cleanup 在连接断开时收尾：退房、解散、注销。
func (s *Server) cleanup(c *hub.Client) {
	delete(s.inWorld, c)
	hadRoom := c.Room != nil
	if c.Room != nil {
		s.leaveRoom(c, "disconnected")
	}
	// Runtime worlds are handled by leaveRoom: it either hands off to another
	// connected member or freezes/checkpoints when no successor exists.
	if s.worlds != nil && !hadRoom {
		if actor, err := identity.Parse(c.PersistentID); err == nil {
			if suspended, suspendErr := s.worlds.DisconnectCoordinator(actor); suspendErr != nil {
				log.Printf("[世界] 断线挂起失败: player=%s err=%v", actor, suspendErr)
			} else {
				for _, record := range suspended {
					log.Printf("[世界] 协调者断线，世界 %s 已冻结于 revision %d",
						record.ID, record.LatestRevision)
				}
			}
		}
	}
	// 还在某个房间排着队就掉线了 → 把那条申请清掉，别留"幽灵申请"
	if c.PendingRoom != nil {
		c.PendingRoom.RemovePending(c.PlayerID)
		c.PendingRoom = nil
	}

	if c.PlayerID != 0 {
		s.mu.Lock()
		delete(s.clients, c.PlayerID)
		s.mu.Unlock()
	}

	s.hub.Remove(c)
}

// ---------------- 消息分发 ----------------

func (s *Server) dispatch(c *hub.Client, raw string) {
	if s.stopping {
		return
	}
	msg, err := proto.Parse(raw)
	if err != nil {
		log.Printf("[忽略] 连接 %d 发来解析不了的内容: %q", c.ID, raw)
		return
	}
	if err := proto.ValidateClientMessage(msg); err != nil {
		log.Printf("[协议] 拒绝连接 %d 的畸形消息: %v", c.ID, err)
		if msg.Type != proto.TypeProtocolRejected {
			sendError(c, proto.ErrorProtocolInvalid)
		}
		return
	}

	if s.verbose {
		log.Printf("[收到] %s: %s", c.Name, raw)
	}

	// Drop queued motion at session boundaries and final parking poses.
	switch msg.Type {
	case proto.TypeWorldJoin, proto.TypeWorldOpen, proto.TypeWorldLeaveRoom, proto.TypeRoomJoin, proto.TypeRoomCreate, proto.TypeRoomLeave, proto.TypeInWorld, proto.TypeEnt:
		s.motion.discard(c)
	case proto.TypeSimAcquire, proto.TypeSimRelease:
		if strings.HasPrefix(msg.Arg(0), "vehicle:") || strings.HasPrefix(msg.Arg(1), "vehicle:") {
			s.motion.discard(c)
		}
	}
	switch msg.Type {
	case proto.TypeHello:
		s.handleHello(c, msg)
	case proto.TypeRename:
		s.handleRename(c, msg)
	case proto.TypeIdentity:
		s.handleIdentity(c, msg)
	case proto.TypePos:
		s.handlePos(c, msg, 0)
	case proto.TypeEntityCells:
		s.handleEntityCells(c, msg)
	case proto.TypeEntityLoaded:
		s.handleEntityLoaded(c, msg)
	case proto.TypeEntityFields, proto.TypeCreaturePatch:
		s.handleEntityFields(c, msg)
	case proto.TypeEntityRemove:
		s.handleEntityRemove(c, msg)
	case proto.TypeEntityBaseline:
		s.handleEntityBaseline(c, msg)
	case proto.TypePlayerState:
		s.handlePlayerState(c, msg)
	case proto.TypeAnim:
		s.handleAnim(c, msg, 0)
	case proto.TypeHand:
		s.handleHand(c, msg, 0)
	case proto.TypeAnimTrig:
		s.handleAnim(c, msg, 0)
	case proto.TypeEnt:
		s.handleEnt(c, msg, 0)
	case proto.TypeVehHealth:
		s.handleVehHealth(c, msg)
	case proto.TypeContMove:
		s.handleCont(c, msg)
	case proto.TypeContTake:
		s.handleCont(c, msg)
	case proto.TypeContEquip:
		s.handleCont(c, msg)
	case proto.TypeContUnequip:
		s.handleCont(c, msg)
	case proto.TypeContSync:
		s.handleCont(c, msg)
	case proto.TypeContSyncBegin:
		s.handleContSyncBegin(c, msg)
	case proto.TypeContSyncEnd:
		s.handleContSyncEnd(c, msg)
	case proto.TypeEnergySet:
		s.handleEnergy(c, msg)
	case proto.TypeEnergyClear:
		s.handleEnergy(c, msg)
	case proto.TypeEnergySnapshot:
		s.handleEnergy(c, msg)
	case proto.TypeEnergySyncBegin:
		s.handleEnergySyncBegin(c, msg)
	case proto.TypeEnergySyncEnd:
		s.handleEnergySyncEnd(c, msg)
	case proto.TypeWorldSet:
		s.handleWorldState(c, msg)
	case proto.TypeWorldRemove:
		s.handleWorldState(c, msg)
	case proto.TypeWorldBatch:
		s.handleWorldBatch(c, msg)
	case proto.TypeWorldCreate:
		s.handleWorldCreate(c, msg)
	case proto.TypeWorldList:
		s.handleWorldList(c, msg)
	case proto.TypeWorldOpen:
		s.handleWorldOpen(c, msg)
	case proto.TypeWorldJoin:
		s.handleWorldJoin(c, msg)
	case proto.TypeWorldClose:
		s.handleWorldClose(c, msg)
	case proto.TypeWorldLeaveRoom:
		s.handleWorldLeaveRoom(c, msg)
	case proto.TypeWorldTransferCreator:
		s.handleWorldTransferCreator(c, msg)
	case proto.TypeWorldDelete:
		s.handleWorldDelete(c, msg)
	case proto.TypeWorldRestore:
		s.handleWorldRestore(c, msg)
	case proto.TypeWorldImportBegin:
		s.handleWorldImportBegin(c, msg)
	case proto.TypeWorldImportFile:
		s.handleWorldImportFile(c, msg)
	case proto.TypeWorldImportMeta:
		s.handleWorldImportMeta(c, msg)
	case proto.TypeWorldImportReady:
		s.handleWorldImportReady(c, msg)
	case proto.TypeWorldDownloadReq:
		s.handleWorldDownloadRequest(c, msg)
	case proto.TypeWorldIconReq:
		s.handleWorldIconRequest(c, msg)
	case proto.TypeWorldRepairReq:
		s.handleWorldRepair(c, msg)
	case proto.TypeWorldRestoreReq:
		s.handleWorldRestoreRequest(c, msg)
	case proto.TypeWorldMembersReq:
		s.handleWorldMembers(c, msg)
	case proto.TypeWorldMemberKick:
		s.handleWorldMemberKick(c, msg)
	case proto.TypeWorldMemberApprove:
		s.handleWorldMemberApprove(c, msg)
	case proto.TypeWorldMemberReject:
		s.handleWorldMemberReject(c, msg)
	case proto.TypeLeaseAcquire:
		s.handleLeaseAcquire(c, msg)
	case proto.TypeLeaseRenew:
		s.handleLeaseRenew(c, msg)
	case proto.TypeLeaseRelease:
		s.handleLeaseRelease(c, msg)
	case proto.TypeSimAcquire:
		s.handleSimAcquire(c, msg)
	case proto.TypeSimRenew:
		s.handleSimRenew(c, msg)
	case proto.TypeSimRelease:
		s.handleSimRelease(c, msg)
	case proto.TypeBase:
		s.handleBase(c, msg)
	case proto.TypeBaseDelta:
		s.handleBaseDelta(c, msg)
	case proto.TypeBaseGone:
		s.handleBaseGone(c, msg)
	case proto.TypeGhost:
		s.handleGhost(c, msg)
	case proto.TypeGhostGone:
		s.handleGhostGone(c, msg)
	case proto.TypeBuilding:
		s.handleBuilding(c, msg)
	case proto.TypeItemPick:
		s.handleItemPick(c, msg)
	case proto.TypeItemDrop:
		s.handleItemDrop(c, msg)
	case proto.TypeTruckIn:
		s.handleTruckIn(c, msg)
	case proto.TypePStat:
		s.handlePStat(c, msg)
	case proto.TypeRespawn:
		s.handleRespawn(c, msg)
	case proto.TypeRoomCreate:
		s.handleRoomCreate(c, msg)
	case proto.TypeRoomList:
		s.handleRoomList(c, msg)
	case proto.TypeRoomPeek:
		s.handleRoomPeek(c, msg)
	case proto.TypeRoomMeta:
		s.handleRoomMeta(c, msg)
	case proto.TypeRoomJoin:
		s.handleRoomJoin(c, msg)
	case proto.TypeRoomLeave:
		s.handleRoomLeave(c)
	case proto.TypeRoomApprove:
		s.handleRoomApprove(c, msg)
	case proto.TypeRoomReject:
		s.handleRoomReject(c, msg)
	case proto.TypeRoomInfo:
		s.handleRoomInfo(c)
	case proto.TypeRoomDissolve:
		s.handleRoomDissolve(c)
	case proto.TypeChat:
		s.handleChat(c, msg)
	case proto.TypeInWorld:
		s.handleInWorld(c)
	case proto.TypeSaveBegin:
		s.handleSaveBegin(c, msg)
	case proto.TypeSaveFile:
		s.handleSaveFile(c, msg)
	case proto.TypeSaveChunk:
		s.handleSaveChunk(c, msg)
	case proto.TypeSaveEnd:
		s.handleSaveEnd(c)
	case proto.TypeSaveReq:
		s.handleSaveReq(c)
	case proto.TypeSaveGet:
		s.handleSaveGet(c, msg)
	default:
		if s.verbose {
			log.Printf("[未知消息] %q（来自 %s）", msg.Type, c.Name)
		}
	}
}

// ---------------- 身份 ----------------

func (s *Server) handleHello(c *hub.Client, msg proto.Message) {
	if c.PlayerID != 0 {
		return // 已经报过名字了
	}

	clientVersionRaw := msg.Arg(2)
	clientVersion, versionErr := strconv.Atoi(clientVersionRaw)
	if versionErr != nil || clientVersion <= 0 {
		c.SendMessage(proto.Build(proto.TypeProtocolRejected,
			"version_required", "0", strconv.Itoa(proto.ProtocolVersion)))
		log.Printf("[拒绝] 协议版本缺失或无效（连接 %d）", c.ID)
		return
	}
	if clientVersion != proto.ProtocolVersion {
		c.SendMessage(proto.Build(proto.TypeProtocolRejected,
			"version_mismatch", strconv.Itoa(clientVersion),
			strconv.Itoa(proto.ProtocolVersion)))
		log.Printf("[拒绝] 协议版本不匹配 client=%d server=%d（连接 %d）",
			clientVersion, proto.ProtocolVersion, c.ID)
		return
	}

	name := msg.Arg(0)
	if name == "" {
		name = "Unnamed player"
	}
	persistentID, idErr := identity.Parse(msg.Arg(1))
	if idErr != nil {
		// Compatibility fallback for old clients and protocol bots. It is
		// deterministic within a remote address + name but not a Steam identity.
		remote := "unknown"
		if c.Conn != nil && c.Conn.RemoteAddr() != nil {
			remote = c.Conn.RemoteAddr().String()
		}
		persistentID, _ = identity.Development(
			"fallback:" + remote + ":" + name)
	}

	s.mu.Lock()
	s.nextPlayerID++
	id := s.nextPlayerID
	s.clients[id] = c
	s.mu.Unlock()

	c.PlayerID = id
	c.Name = name
	c.PersistentID = string(persistentID)
	c.PersistentIDLocked = idErr == nil

	c.SendMessage(proto.Build(proto.TypeWelcome,
		strconv.Itoa(id), string(persistentID), strconv.Itoa(proto.ProtocolVersion)))
	log.Printf("[上线] %s（playerId=%d）", name, id)
}

// handleRename 改名字。
//
// 为什么要单独一条：插件加载时 Steamworks 还没初始化，拿不到 Steam 昵称，
// 只能先叫"玩家"；等 Steam 好了再补发一次改名。
func (s *Server) handleRename(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 {
		return
	}
	name := msg.Arg(0)
	if name == "" || name == c.Name {
		return
	}

	c.Name = name
	log.Printf("[改名] playerId=%d → %s", c.PlayerID, name)

	// 在房间里的话，通知同房间的人更新成员名
	if c.Room != nil {
		c.Room.Broadcast(proto.Build(proto.TypeRoomMember, strconv.Itoa(c.PlayerID), name), 0)
	}
}

func (s *Server) handleIdentity(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.PersistentIDLocked {
		return
	}
	persistentID, err := identity.Parse(msg.Arg(0))
	if err != nil {
		return
	}
	c.PersistentID = string(persistentID)
	c.PersistentIDLocked = true
}

// ---------------- 不可靠通道（裸 UDP） ----------------

// sendLossy 把一条“状态类”消息（POS/ANIM/HAND）发给同房间其他人：
//   - UDP/KCP 连接 → 裸 UDP 数据报 «U <seq> <原消息行>»（不重传、不保序）
//   - TCP 连接     → 还走原来的可靠通道（老客户端不受影响）
func (s *Server) sendLossy(c *hub.Client, seq uint32, out []byte) {
	head := "U " + strconv.FormatUint(uint64(seq), 10) + " "
	for _, m := range c.Room.Members() {
		if m.PlayerID == c.PlayerID {
			continue
		}
		if mc, ok := m.Sender.(*hub.Client); ok {
			if rc, ok2 := mc.Conn.(transport.RawConn); ok2 {
				datagram := make([]byte, len(head)+len(out))
				copy(datagram, head)
				copy(datagram[len(head):], out)
				_ = rc.WriteRaw(datagram)
				continue
			}
		}
		m.Sender.SendMessage(out)
	}
}

// HandleRaw 处理一条客户端发来的裸 UDP 数据报。
// 数据报格式: "U <seq> <TYPE> <args...>"（args 和 TCP 消息一样是 URL 编码的）。
// 发送者身份用“源地址 → 连接”的映射（同一个 UDP socket，KCP 会话的 RemoteAddr 就是它），
// **不是**包里的 playerId。
func (s *Server) HandleRaw(addr net.Addr, data []byte) {
	if len(data) > 1200 {
		return
	}
	parts := strings.Split(string(data), " ")
	if len(parts) < 4 || parts[0] != "U" {
		return
	}
	seq, err := strconv.ParseUint(parts[1], 10, 32)
	if err != nil {
		return
	}
	typ := parts[2]
	args := make([]string, len(parts)-3)
	for i, a := range parts[3:] {
		if d, e := url.PathUnescape(a); e == nil {
			args[i] = d
		} else {
			args[i] = a
		}
	}

	c := s.hub.ByRemoteAddr(addr.String())
	if c == nil {
		return
	}

	msg := proto.Message{Type: typ, Args: args}
	if err := proto.ValidateClientMessage(msg); err != nil {
		return
	}
	if seq == 0 || (typ != proto.TypePos && typ != proto.TypeEnt && typ != proto.TypeAnim && typ != proto.TypeHand) {
		return
	}
	if s.motion.push(c, msg, uint32(seq)) {
		go s.drainMotion()
	}
}

func (s *Server) applyRaw(c *hub.Client, msg proto.Message, seq uint32) {
	switch msg.Type {
	case proto.TypePos:
		s.handlePos(c, msg, seq)
	case proto.TypeAnim:
		s.handleAnim(c, msg, uint32(seq))
	case proto.TypeHand:
		s.handleHand(c, msg, uint32(seq))
	case proto.TypeEnt:
		s.handleEnt(c, msg, uint32(seq))
	}
}

// ---------------- 位置 ----------------

func validCabinPose(args []string) bool {
	if len(args) != 6 || !validDurableUID(args[0]) || (args[5] != "0" && args[5] != "1") {
		return false
	}
	for _, raw := range args[1:5] {
		v, err := strconv.ParseFloat(raw, 32)
		if err != nil || math.IsNaN(v) || math.Abs(v) > 512 {
			return false
		}
	}
	return true
}

// handlePos：位置只在"同一个房间"里同步。
//
// 注意 payload 里的 playerId 一律用服务器记的，不信任客户端发来的 ——
// 否则谁都能冒充别人发位置。
func (s *Server) handlePos(c *hub.Client, msg proto.Message, seq uint32) {
	if c.PlayerID == 0 || c.Room == nil {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		if position, ok := positionFromPosMessage(msg); ok {
			for _, message := range s.worldPersistence.updatePosition(
				c.Room.ID, c.PlayerID, position,
			) {
				c.SendMessage(message)
			}
		}
		// A loading client can prefetch its cell, but has no visible avatar yet.
		if !s.inWorld[c] {
			return
		}
	}

	// Cabin coordinates only affect rendering. Interest management always
	// uses the world coordinates above, and only the owner can claim a seat.
	args := []string{strconv.Itoa(c.PlayerID), msg.Arg(1), msg.Arg(2), msg.Arg(3), msg.Arg(4)}
	if len(msg.Args) == 11 && validCabinPose(msg.Args[5:]) {
		pilot := "0"
		if msg.Arg(10) == "1" && s.canPublishVehicleMotion(c, msg.Arg(5)) {
			pilot = "1"
		}
		args = append(args, msg.Args[5:10]...)
		args = append(args, pilot)
	}
	out := proto.Build(proto.TypePos, args...)
	if seq != 0 {
		s.sendLossy(c, seq, out)
		return
	}
	c.Room.Broadcast(out, c.PlayerID)
}

// handleAnim：动画参数同步。跟位置一样只在"同一个房间"里转发，
// 并且 playerId 一律用服务器记的那个（防止冒充）。
func (s *Server) handleAnim(c *hub.Client, msg proto.Message, seq uint32) {
	// 注意：ANIM 也可以只有 1 个参数 —— 例如客户端每帧检测到的瞬时布尔脉冲
	// （using_tool=1，挥刀/用工具那一帧）。之前这里写 < 2，单参数消息直接被丢掉，
	// 所以对面的挥刀动画永远触发不了。
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	if !s.inWorld[c] && s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		return
	}

	// 注意：C→S 的 ANIM **没有** 开头的 playerId 字段（POS 才有）。
	// 所以这里要把 msg.Args 全部转发，不能从 [1:] 开始 —— 否则第一个参数会被丢掉。
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeAnim, args...)
	if seq != 0 {
		s.sendLossy(c, seq, out)
		return
	}
	c.Room.Broadcast(out, c.PlayerID)
}

// handleVehHealth：载具耐久（healthFraction）。同房间转发，带服务器记的 playerId。
func (s *Server) handleCont(c *hub.Client, msg proto.Message) {
	s.processCont(c, msg, nil)
}

func (s *Server) processCont(c *hub.Client, msg proto.Message, grant *worldlease.PendingGrant) {
	if c.PlayerID == 0 || c.Room == nil || !validContainerMessage(msg) {
		return
	}
	args := append([]string{strconv.Itoa(c.PlayerID)}, msg.Args...)
	out := proto.Build(msg.Type, args...)

	if msg.Type == proto.TypeContSync {
		// Snapshot chunks are only valid inside a host-started transaction.
		state := s.containerSyncs[c.Room.ID]
		if state == nil || state.hostID != c.PlayerID || state.generation != msg.Arg(1) {
			return
		}
		if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
			s.worldPersistence.observeContainerSnapshot(c.Room.ID, c.PlayerID, msg)
		}
		state.snapshot = append(state.snapshot, syncSnapshotMessage{
			Data:   out,
			Entity: msg.Arg(0),
		})
		return
	}

	// A live delta that races with a snapshot must survive it. Hold the
	// delta until END; every client then receives snapshot → END → deltas.
	state := s.containerSyncs[c.Room.ID]
	if state != nil && len(state.buffered) >= maxBufferedContainerMessages {
		s.abortContainerSync(c.Room, state)
		state = nil
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := persistentIdentity(c)
		if !ok {
			s.worldError(c, "sync", "identity_required")
			return
		}
		write := containerWrite{grant: grant}
		if state != nil {
			write.queue = true
			write.taken = state.pendingTake(c, msg.Arg(0))
		}
		if err := s.worldPersistence.processContainerMutation(
			c.Room.ID, actor, c.PlayerID, msg, write,
		); err != nil {
			log.Printf("[世界] 容器增量写入失败 room=%s actor=%s: %v",
				c.Room.ID, actor, err)
			if errors.Is(err, worldlease.ErrNoLease) || errors.Is(err, worldlease.ErrBusy) {
				c.SendMessage(proto.Build(proto.TypeLeaseDenied, "mutation",
					"container:"+msg.Arg(1), leaseErrorCode(err)))
				return
			}
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}

	if state != nil {
		state.buffered = append(state.buffered, out)
		s.mutationOrder++
		state.worldMutations = append(state.worldMutations, bufferedContainerMutation{
			grant:  s.trackPending(c, "container:"+msg.Arg(1)),
			order:  s.mutationOrder,
			Client: c,
			Msg:    msg,
		})
		log.Printf("[容器] %s/%s 被快照屏障暂存（%d 条）",
			c.Name, msg.Type, len(state.buffered))
		return
	}

	// Include the sender: these are ordered state transitions, not merely
	// notifications. Replaying our own transition is idempotent and lets every
	// client converge when two players move the same item concurrently.
	s.broadcastContainer(c.Room, msg.Arg(1), c.PlayerID, out)
	log.Printf("[容器] %s/%s → 房间 %s", c.Name, msg.Type, c.Room.ID)
}

func (s *Server) handleContSyncBegin(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || !c.Room.IsHost(c.PlayerID) ||
		!validContainerGeneration(msg) {
		return
	}

	if old := s.containerSyncs[c.Room.ID]; old != nil {
		s.flushContainerSync(c.Room, old)
	}
	state := &containerSyncState{
		generation: msg.Arg(0),
		hostID:     c.PlayerID,
	}
	s.containerSyncs[c.Room.ID] = state
	c.Room.Broadcast(proto.Build(proto.TypeContSyncBegin,
		strconv.Itoa(c.PlayerID), state.generation), 0)
	log.Printf("[容器] %s 开始快照 %s（房间 %s）", c.Name, state.generation, c.Room.ID)
}

func (s *Server) handleContSyncEnd(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || !c.Room.IsHost(c.PlayerID) ||
		!validContainerGeneration(msg) {
		return
	}
	state := s.containerSyncs[c.Room.ID]
	if state == nil || state.hostID != c.PlayerID || state.generation != msg.Arg(0) {
		return
	}

	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := persistentIdentity(c)
		if !ok {
			s.worldError(c, "sync", "identity_required")
			return
		}
		if err := s.worldPersistence.completeContainerSnapshot(
			c.Room.ID, actor, c.PlayerID, state.generation, state.worldMutations,
		); err != nil {
			log.Printf("[世界] 容器快照写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	delete(s.containerSyncs, c.Room.ID)
	for _, snapshot := range state.snapshot {
		s.broadcastContainer(c.Room, snapshot.Entity, c.PlayerID,
			snapshot.Data)
	}
	c.Room.Broadcast(proto.Build(proto.TypeContSyncEnd,
		strconv.Itoa(c.PlayerID), state.generation), 0)
	for index, buffered := range state.buffered {
		if index < len(state.worldMutations) {
			mutation := state.worldMutations[index]
			s.broadcastContainer(c.Room, mutation.Msg.Arg(1),
				mutation.Client.PlayerID, buffered)
		} else {
			c.Room.Broadcast(buffered, 0)
		}
	}
	log.Printf("[容器] %s 结束快照 %s，放行 %d 条增量",
		c.Name, state.generation, len(state.buffered))
}

func (s *Server) flushContainerSync(r *room.Room, state *containerSyncState) {
	if s.worldPersistence != nil {
		s.worldPersistence.applyBufferedContainerMutations(r.ID, state.worldMutations)
		s.worldPersistence.discardContainerSnapshot(r.ID, state.generation)
	}
	for index, buffered := range state.buffered {
		if index < len(state.worldMutations) {
			mutation := state.worldMutations[index]
			s.broadcastContainer(r, mutation.Msg.Arg(1),
				mutation.Client.PlayerID, buffered)
		} else {
			r.Broadcast(buffered, 0)
		}
	}
	delete(s.containerSyncs, r.ID)
}

func (s *Server) abortContainerSync(r *room.Room, state *containerSyncState) {
	log.Printf("[容器同步] 房间 %s 的暂存增量超过 %d 条，放弃本次快照并放行增量",
		r.ID, maxBufferedContainerMessages)
	s.flushContainerSync(r, state)
}

func validContainerGeneration(msg proto.Message) bool {
	return len(msg.Args) == 1 && msg.Arg(0) != "" && len(msg.Arg(0)) <= 64
}

// ---------------- EnergyMixin 电池槽 ----------------

func (s *Server) handleEnergy(c *hub.Client, msg proto.Message) {
	s.processEnergy(c, msg, nil)
}

func (s *Server) processEnergy(c *hub.Client, msg proto.Message, grant *worldlease.PendingGrant) {
	if c.PlayerID == 0 || c.Room == nil || !validEnergyMessage(msg) {
		return
	}
	args := append([]string{strconv.Itoa(c.PlayerID)}, msg.Args...)
	out := proto.Build(msg.Type, args...)

	if msg.Type == proto.TypeEnergySnapshot {
		state := s.energySyncs[c.Room.ID]
		if state == nil || state.hostID != c.PlayerID || state.generation != msg.Arg(0) {
			return
		}
		if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
			s.worldPersistence.observeEnergySnapshot(c.Room.ID, c.PlayerID, msg)
		}
		index, _ := msg.IntArg(2)
		state.snapshot = append(state.snapshot, syncSnapshotMessage{
			Data:   out,
			Entity: msg.Arg(1),
			Index:  index,
		})
		return
	}

	var actor identity.ID
	active := s.worldPersistence != nil &&
		s.worldPersistence.isActive(c.Room.ID)
	if active {
		var ok bool
		actor, ok = persistentIdentity(c)
		if !ok {
			s.worldError(c, "sync", "identity_required")
			return
		}
		if err := s.worldPersistence.authorizeEnergyMutation(
			c.Room.ID, actor, c.PlayerID, msg, grant,
		); err != nil {
			c.SendMessage(proto.Build(proto.TypeLeaseDenied, "mutation",
				"energy:"+msg.Arg(0), leaseErrorCode(err)))
			return
		}
	}

	if state := s.energySyncs[c.Room.ID]; state != nil {
		if len(state.buffered) >= maxBufferedContainerMessages {
			s.abortEnergySync(c.Room, state)
		} else {
			state.buffered = append(state.buffered, out)
			s.mutationOrder++
			state.energyMutations = append(state.energyMutations, bufferedContainerMutation{
				grant:  s.trackPending(c, "energy:"+msg.Arg(0)),
				order:  s.mutationOrder,
				Client: c,
				Msg:    msg,
			})
			log.Printf("[电池] %s/%s 被快照屏障暂存（%d 条）",
				c.Name, msg.Type, len(state.buffered))
			return
		}
	}
	if active {
		if err := s.worldPersistence.applyEnergy(
			c.Room.ID, actor, c.PlayerID, msg,
		); err != nil {
			log.Printf("[世界] 电池增量写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}

	index, _ := msg.IntArg(1)
	s.broadcastEnergy(c.Room, msg.Arg(0), index, c.PlayerID, out)
	log.Printf("[电池] %s/%s → 房间 %s", c.Name, msg.Type, c.Room.ID)
}

func (s *Server) handleEnergySyncBegin(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || !c.Room.IsHost(c.PlayerID) ||
		!validContainerGeneration(msg) {
		return
	}
	if old := s.energySyncs[c.Room.ID]; old != nil {
		s.flushEnergySync(c.Room, old)
	}
	state := &containerSyncState{generation: msg.Arg(0), hostID: c.PlayerID}
	s.energySyncs[c.Room.ID] = state
	c.Room.Broadcast(proto.Build(proto.TypeEnergySyncBegin,
		strconv.Itoa(c.PlayerID), state.generation), 0)
	log.Printf("[电池] %s 开始快照 %s（房间 %s）", c.Name, state.generation, c.Room.ID)
}

func (s *Server) handleEnergySyncEnd(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || !c.Room.IsHost(c.PlayerID) ||
		!validContainerGeneration(msg) {
		return
	}
	state := s.energySyncs[c.Room.ID]
	if state == nil || state.hostID != c.PlayerID || state.generation != msg.Arg(0) {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := persistentIdentity(c)
		if !ok {
			s.worldError(c, "sync", "identity_required")
			return
		}
		if err := s.worldPersistence.completeEnergySnapshot(
			c.Room.ID, actor, state.generation, state.energyMutations,
		); err != nil {
			log.Printf("[世界] 电池快照写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	delete(s.energySyncs, c.Room.ID)
	for _, snapshot := range state.snapshot {
		s.broadcastEnergy(c.Room, snapshot.Entity, snapshot.Index,
			c.PlayerID, snapshot.Data)
	}
	c.Room.Broadcast(proto.Build(proto.TypeEnergySyncEnd,
		strconv.Itoa(c.PlayerID), state.generation), 0)
	for index, buffered := range state.buffered {
		if index < len(state.energyMutations) {
			mutation := state.energyMutations[index]
			slotIndex, _ := mutation.Msg.IntArg(1)
			s.broadcastEnergy(c.Room, mutation.Msg.Arg(0),
				slotIndex, mutation.Client.PlayerID, buffered)
		} else {
			c.Room.Broadcast(buffered, 0)
		}
	}
	log.Printf("[电池] %s 结束快照 %s，放行 %d 条增量",
		c.Name, state.generation, len(state.buffered))
}

func (s *Server) flushEnergySync(r *room.Room, state *containerSyncState) {
	if s.worldPersistence != nil {
		s.worldPersistence.applyBufferedEnergyMutations(r.ID, state.energyMutations)
		s.worldPersistence.discardEnergySnapshot(r.ID, state.generation)
	}
	for index, buffered := range state.buffered {
		if index < len(state.energyMutations) {
			mutation := state.energyMutations[index]
			slotIndex, _ := mutation.Msg.IntArg(1)
			s.broadcastEnergy(r, mutation.Msg.Arg(0),
				slotIndex, mutation.Client.PlayerID, buffered)
		} else {
			r.Broadcast(buffered, 0)
		}
	}
	delete(s.energySyncs, r.ID)
}

func (s *Server) abortEnergySync(r *room.Room, state *containerSyncState) {
	log.Printf("[电池] 房间 %s 的暂存增量超过 %d 条，放弃本次快照并放行增量",
		r.ID, maxBufferedContainerMessages)
	s.flushEnergySync(r, state)
}

func validEnergyMessage(msg proto.Message) bool {
	indexValid := func(value string) bool {
		index, err := strconv.Atoi(value)
		return err == nil && index >= 0 && index < 1024
	}
	chargeValid := func(value string) bool {
		charge, err := strconv.ParseFloat(value, 64)
		return err == nil && charge >= 0 && charge <= 1
	}
	switch msg.Type {
	case proto.TypeEnergySet:
		return len(msg.Args) == 5 && msg.Arg(0) != "" && indexValid(msg.Arg(1)) &&
			msg.Arg(2) != "" && chargeValid(msg.Arg(4))
	case proto.TypeEnergyClear:
		return len(msg.Args) == 2 && msg.Arg(0) != "" && indexValid(msg.Arg(1))
	case proto.TypeEnergySnapshot:
		return len(msg.Args) == 6 && msg.Arg(0) != "" && msg.Arg(1) != "" &&
			indexValid(msg.Arg(2)) && chargeValid(msg.Arg(5))
	default:
		return false
	}
}

// handleWorldState forwards host-authoritative runtime/progress maps.
// Guests never publish here, so a guest's local simulation cannot overwrite
// the host's clock, story state, base runtime or creature state.
func (s *Server) handleWorldState(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || !c.Room.IsHost(c.PlayerID) {
		return
	}
	ok := false
	switch msg.Type {
	case proto.TypeWorldSet:
		ok = len(msg.Args) == 3 && msg.Arg(0) != "" && msg.Arg(1) != "" &&
			len(msg.Arg(0)) <= 64 && len(msg.Arg(1)) <= 256 && len(msg.Arg(2)) <= 4096
	case proto.TypeWorldRemove:
		ok = len(msg.Args) == 2 && msg.Arg(0) != "" && msg.Arg(1) != "" &&
			len(msg.Arg(0)) <= 64 && len(msg.Arg(1)) <= 256
	}
	if !ok {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, actorOK := persistentIdentity(c)
		if !actorOK {
			s.worldError(c, "sync", "identity_required")
			return
		}
		if err := s.worldPersistence.applyRuntime(c.Room.ID, actor, msg); err != nil {
			log.Printf("[世界] 运行时状态写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	args := append([]string{strconv.Itoa(c.PlayerID)}, msg.Args...)
	c.Room.Broadcast(proto.Build(msg.Type, args...), c.PlayerID)
}

// ---------------- 持久联机世界管理 ----------------

func (s *Server) handleWorldCreate(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "create", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "create", "identity_required")
		return
	}
	maxPlayers, err := msg.IntArg(1)
	if err != nil {
		s.worldError(c, "create", "invalid_max_players")
		return
	}
	joinMode := world.JoinOpen
	if len(msg.Args) >= 3 && msg.Arg(2) != "" {
		joinMode = world.JoinMode(msg.Arg(2))
		if joinMode != world.JoinOpen && joinMode != world.JoinApply {
			s.worldError(c, "create", "invalid_policy")
			return
		}
	}
	public := false
	if len(msg.Args) >= 4 {
		switch msg.Arg(3) {
		case "", "0":
			public = false
		case "1":
			public = true
		default:
			s.worldError(c, "create", "invalid_policy")
			return
		}
	}
	record, err := s.worlds.CreateWithPolicy(
		actor, msg.Arg(0), maxPlayers, joinMode, public)
	if err != nil {
		s.worldError(c, "create", worldErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldCreated,
		record.ID, record.Name, string(record.Status),
		strconv.Itoa(record.MaxPlayers), string(record.EffectiveJoinMode()),
		boolDigit(record.Public)))
}

func (s *Server) handleWorldList(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "list", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "list", "identity_required")
		return
	}
	query := ""
	if len(msg.Args) > 0 {
		query = msg.Arg(0)
	}
	mine := len(msg.Args) > 1 && msg.Arg(1) == "mine"
	if len(msg.Args) > 1 && !mine {
		s.worldError(c, "list", "invalid_policy")
		return
	}
	var records []world.Record
	var err error
	if mine {
		records, err = s.worlds.ListFor(actor)
	} else {
		records, err = s.worlds.ListLobby(actor, query)
	}
	for _, record := range records {
		record = s.ensureLegacySaveMeta(record)
		if !mine && !s.worldReadyForDiscovery(record) {
			continue
		}
		if !mine && query == "" && !s.worldHasOnlineMember(record) {
			continue
		}
		creator := 0
		if record.Creator == actor {
			creator = 1
		}
		last := int64(0)
		if !record.LastPlayedAt.IsZero() {
			last = record.LastPlayedAt.Unix()
		}
		var baseBytes int64
		for _, file := range record.BaseFiles {
			baseBytes += int64(file.Size)
		}
		access := ""
		if record.IsMember(actor) {
			access = "member"
		} else if record.HasApplication(actor) {
			access = "pending"
		}
		hostName := record.HostName
		if hostName == "" {
			hostName = s.connectedIdentityName(record.Creator)
		}
		c.SendMessage(proto.Build(proto.TypeWorldItem,
			record.ID, record.Name, string(record.Status),
			strconv.Itoa(len(record.Members)), strconv.Itoa(record.MaxPlayers),
			strconv.Itoa(creator), strconv.FormatInt(last, 10),
			strconv.FormatUint(record.LatestRevision, 10),
			strconv.FormatUint(record.CheckpointRevision, 10),
			string(record.RoleOf(actor)), string(record.EffectiveJoinMode()),
			boolDigit(record.Public), access,
			strconv.FormatInt(baseBytes, 10),
			strconv.Itoa(len(record.BaseFiles)),
			string(record.Creator),
			record.SaveSummary,
			strings.Join(record.SaveIcons, ","),
			boolDigit(record.HasScreenshot),
			hostName))
	}
	c.SendMessage(proto.Build(proto.TypeWorldListEnd))
	if err != nil {
		log.Printf("[世界] 列出 %s 的世界时有损坏记录: %v", actor, err)
	}
}

// worldReadyForDiscovery keeps a World out of the lobby and exact-UID search
// until all host preparation is complete. ACTIVE alone is too early: the
// manifest becomes active before the host uploads/loads the save, restores
// materialized state, spawns, and sends INWORLD.
func (s *Server) worldReadyForDiscovery(record world.Record) bool {
	if record.Status != world.StatusActive || record.BaseSaveID == "" ||
		len(record.BaseFiles) == 0 {
		return false
	}
	runtimeRoom, ok := s.worldRuntime.get(record.ID)
	if !ok || runtimeRoom == nil {
		return false
	}
	host, ok := s.clientOf(runtimeRoom.HostID)
	if !ok || host == nil || host.Room != runtimeRoom {
		return false
	}
	return s.inWorld[host]
}

func (s *Server) handleWorldOpen(c *hub.Client, msg proto.Message) {
	s.openWorldSession(c, msg.Arg(0), false)
}

func (s *Server) handleWorldJoin(c *hub.Client, msg proto.Message) {
	s.openWorldSession(c, msg.Arg(0), true)
}

func (s *Server) openWorldSession(c *hub.Client, worldID string, join bool) {
	if s.worlds == nil {
		s.worldError(c, "open", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "open", "identity_required")
		return
	}
	if c.PlayerID == 0 {
		s.worldError(c, "open", "identity_required")
		return
	}
	if c.Room != nil && c.Room.ID != worldID {
		s.worldError(c, "open", "already_in_session")
		return
	}
	if join {
		readyRecord, readyErr := s.worlds.Get(worldID)
		if readyErr != nil {
			s.worldError(c, "join", worldErrorCode(readyErr))
			return
		}
		if !s.worldReadyForDiscovery(readyRecord) {
			s.worldError(c, "join", "room_not_ready")
			return
		}
		record, pending, err := s.worlds.RequestJoin(actor, worldID)
		if err != nil {
			s.worldError(c, "join", worldErrorCode(err))
			return
		}
		if pending {
			c.SendMessage(proto.Build(proto.TypeWorldJoinPending, worldID))
			s.sendWorldIdentity(record.Creator,
				proto.Build(proto.TypeWorldApplicant, worldID, string(actor)))
			return
		}
	}

	_, hasRuntime := s.worldRuntime.get(worldID)
	var record world.Record
	var err error
	if hasRuntime {
		record, err = s.worlds.JoinActive(actor, worldID)
	} else {
		record, err = s.worlds.Open(actor, worldID)
		if errors.Is(err, worldmanager.ErrActive) {
			// There is no runtime room in this process, so an ACTIVE
			// manifest is left over from a previous server process.
			record, err = s.worlds.ReclaimActive(actor, worldID)
		}
	}
	if err != nil {
		s.worldError(c, "open", worldErrorCode(err))
		return
	}

	if !hasRuntime && s.worldPersistence != nil {
		if err := s.worldPersistence.prepare(worldID, record.LatestRevision); err != nil {
			log.Printf("[世界] 打开 delta journal 失败 %s: %v", worldID, err)
			if _, rollbackErr := s.worlds.SuspendIfActive(worldID); rollbackErr != nil {
				log.Printf("[世界] delta 打开失败后回滚 %s 失败: %v", worldID, rollbackErr)
			}
			s.worldError(c, "open", "state_unavailable")
			return
		}
	}
	runtimeRoom, err := s.worldRuntime.attach(c, record)
	if err != nil {
		if !hasRuntime {
			if s.worldPersistence != nil {
				s.worldPersistence.finish(worldID)
			}
			if _, rollbackErr := s.worlds.SuspendIfActive(worldID); rollbackErr != nil {
				log.Printf("[世界] 绑定 runtime 失败后回滚 %s 失败: %v", worldID, rollbackErr)
			}
		}
		s.worldError(c, "open", worldSessionErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldOpened,
		record.ID, string(record.Status), string(record.Coordinator),
		strconv.FormatUint(record.LatestRevision, 10),
		strconv.Itoa(runtimeRoom.HostID)))
}

func (s *Server) handleWorldClose(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "close", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "close", "identity_required")
		return
	}
	worldID := msg.Arg(0)
	if c.Room == nil || c.Room.ID != worldID || !c.Room.IsHost(c.PlayerID) {
		s.worldError(c, "close", "not_coordinator")
		return
	}
	if s.worldPersistence != nil {
		if err := s.worldPersistence.checkpoint(worldID); err != nil {
			log.Printf("[世界] 关闭前保存失败 %s: %v", worldID, err)
			s.worldError(c, "close", "state_write_failed")
			return
		}
	}
	record, err := s.worlds.Close(actor, worldID)
	if err != nil {
		s.worldError(c, "close", worldErrorCode(err))
		return
	}
	// A client treats WORLD_CLOSED as proof that the session is safely
	// suspended. Checkpoint and manifest sync must finish before that message.
	s.revokeWorldScopeAuthority(worldID)
	if s.worldPersistence != nil {
		if err := s.worldPersistence.detach(worldID); err != nil {
			log.Printf("[世界] 关闭 journal 失败 %s: %v", worldID, err)
			s.worldError(c, "close", "state_write_failed")
			s.leaveRoom(c, "journal close failed")
			return
		}
	}
	c.SendMessage(proto.Build(proto.TypeWorldClosed,
		record.ID, string(record.Status),
		strconv.FormatUint(record.CheckpointRevision, 10)))
	s.leaveRoom(c, "world closed")
}

func (s *Server) handleWorldRestoreRequest(c *hub.Client, msg proto.Message) {
	if s.worldPersistence == nil || c.Room == nil {
		return
	}
	worldID := msg.Arg(0)
	if c.Room.ID != worldID || !s.worldPersistence.isActive(worldID) {
		s.worldError(c, "restore", "not_in_session")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "restore", "identity_required")
		return
	}
	if _, err := s.worlds.GetForMember(actor, worldID); err != nil {
		s.worldError(c, "restore", worldErrorCode(err))
		return
	}
	if err := s.worldPersistence.restore(c, worldID); err != nil {
		log.Printf("[恢复] 刷新待保存状态失败 world=%s: %v", worldID, err)
		s.worldError(c, "restore", "state_write_failed")
	}
}

func (s *Server) handleWorldDelete(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "delete", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "delete", "identity_required")
		return
	}
	record, err := s.worlds.Delete(actor, msg.Arg(0))
	if err != nil {
		s.worldError(c, "delete", worldErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldDeleted, record.ID))
}

func (s *Server) handleWorldRestore(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "restore", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "restore", "identity_required")
		return
	}
	record, err := s.worlds.Restore(actor, msg.Arg(0))
	if err != nil {
		s.worldError(c, "restore", worldErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldRestored,
		record.ID, string(record.Status)))
}

func (s *Server) handleWorldImportBegin(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "import", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "import", "identity_required")
		return
	}
	worldID := msg.Arg(0)
	total, errTotal := msg.IntArg(1)
	fileCount, errCount := msg.IntArg(2)
	if errTotal != nil || errCount != nil || total <= 0 || total > maxSaveSize ||
		fileCount < 0 || fileCount > 4096 {
		s.worldError(c, "import", "invalid_import")
		return
	}
	record, err := s.worlds.GetForMember(actor, worldID)
	if err != nil {
		s.worldError(c, "import", worldErrorCode(err))
		return
	}
	if record.Creator != actor || record.Status != world.StatusCreating {
		s.worldError(c, "import", "invalid_state")
		return
	}
	s.worldImportsMu.Lock()
	s.pruneWorldImportsLocked()
	s.worldImports[worldID] = &worldImportState{
		worldID: worldID,
		actor:   actor,
		total:   total,
		files:   make([]world.BaseFile, 0, fileCount),
		count:   fileCount,
		blob:    make([]byte, 0, min(total, 1<<20)),
		created: time.Now(),
		client:  c,
	}
	s.worldImportsMu.Unlock()
}

func (s *Server) handleWorldImportFile(c *hub.Client, msg proto.Message) {
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "import", "identity_required")
		return
	}
	worldID := msg.Arg(0)
	path := msg.Arg(1)
	size, err := msg.IntArg(2)
	if !world.ValidBaseFilePath(path) || err != nil || size < 0 {
		s.worldError(c, "import", "invalid_import")
		return
	}
	s.worldImportsMu.Lock()
	s.pruneWorldImportsLocked()
	state := s.worldImports[worldID]
	if state == nil || state.actor != actor {
		s.worldImportsMu.Unlock()
		s.worldError(c, "import", "invalid_import")
		return
	}
	if len(state.files) >= state.count {
		s.worldImportsMu.Unlock()
		s.worldError(c, "import", "invalid_import")
		return
	}
	for _, file := range state.files {
		if file.Path == path {
			s.worldImportsMu.Unlock()
			s.worldError(c, "import", "invalid_import")
			return
		}
	}
	state.files = append(state.files, world.BaseFile{Path: path, Size: size})
	s.worldImportsMu.Unlock()
}

func (s *Server) handleWorldImportReady(c *hub.Client, msg proto.Message) {
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "import", "identity_required")
		return
	}
	worldID := msg.Arg(0)
	s.worldImportsMu.Lock()
	s.pruneWorldImportsLocked()
	state := s.worldImports[worldID]
	if state == nil || state.actor != actor || len(state.files) != state.count {
		s.worldImportsMu.Unlock()
		s.worldError(c, "import", "invalid_import")
		return
	}
	raw := make([]byte, 16)
	if _, err := cryptorand.Read(raw); err != nil {
		s.worldImportsMu.Unlock()
		s.worldError(c, "import", "internal_error")
		return
	}
	state.token = hex.EncodeToString(raw)
	state.created = time.Now()
	token := state.token
	s.worldImportsMu.Unlock()
	c.SendMessage(proto.Build(proto.TypeWorldImportTicket, worldID, token))
}

func (s *Server) pruneWorldImportsLocked() {
	cutoff := time.Now().Add(-5 * time.Minute)
	for id, state := range s.worldImports {
		if state.created.Before(cutoff) {
			delete(s.worldImports, id)
		}
	}
}

// serveWorldUpTCP accepts the gzip blob after a KCP-issued one-time ticket.
func (s *Server) serveWorldUpTCP(conn transport.Conn, rest string) {
	fields := strings.Fields(rest)
	if len(fields) < 2 || len(fields[0]) != 32 {
		return
	}
	token := fields[0]
	total, _ := strconv.Atoi(fields[1])

	s.worldImportsMu.Lock()
	s.pruneWorldImportsLocked()
	var state *worldImportState
	for _, candidate := range s.worldImports {
		if candidate.token == token {
			state = candidate
			break
		}
	}
	s.worldImportsMu.Unlock()
	if state == nil || total != state.total {
		return
	}
	defer func() {
		s.worldImportsMu.Lock()
		if current := s.worldImports[state.worldID]; current == state {
			delete(s.worldImports, state.worldID)
		}
		s.worldImportsMu.Unlock()
	}()

	for {
		raw, err := conn.ReadMessage()
		if err != nil {
			return
		}
		line := string(raw)
		if line == "UDATA_END" {
			break
		}
		if !strings.HasPrefix(line, "UDATA ") {
			continue
		}
		rest2 := line[len("UDATA "):]
		sp := strings.IndexByte(rest2, ' ')
		if sp < 0 {
			continue
		}
		data, err := base64.RawURLEncoding.DecodeString(rest2[sp+1:])
		if err != nil || len(state.blob)+len(data) > state.total {
			return
		}
		state.blob = append(state.blob, data...)
	}
	if len(state.blob) != state.total {
		state.client.SendMessage(proto.Build(proto.TypeWorldError, "import", "size_mismatch"))
		return
	}
	record, err := s.worlds.ImportBase(
		state.actor, state.worldID, bytes.NewReader(state.blob), state.files...)
	if err != nil {
		log.Printf("[世界] %s 导入 base save 失败: %v", state.worldID, err)
		state.client.SendMessage(proto.Build(proto.TypeWorldError, "import", worldErrorCode(err)))
		return
	}
	log.Printf("[世界] %s base save 导入完成: %s（%d 字节 / %d 文件）",
		record.ID, record.BaseSaveID, state.total, len(state.files))
	state.client.SendMessage(proto.Build(proto.TypeWorldImportDone,
		record.ID, record.BaseSaveID))
}

func (s *Server) handleWorldDownloadRequest(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "download", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "download", "identity_required")
		return
	}
	worldID := msg.Arg(0)
	record, err := s.worlds.GetForMember(actor, worldID)
	if err != nil {
		s.worldError(c, "download", worldErrorCode(err))
		return
	}
	if record.BaseSaveID == "" {
		s.worldError(c, "download", "not_ready")
		return
	}
	file, _, err := s.worlds.Store().OpenBase(worldID)
	if err != nil {
		s.worldError(c, "download", worldErrorCode(err))
		return
	}
	info, statErr := file.Stat()
	_ = file.Close()
	if statErr != nil {
		s.worldError(c, "download", "internal_error")
		return
	}
	raw := make([]byte, 16)
	if _, err := cryptorand.Read(raw); err != nil {
		s.worldError(c, "download", "internal_error")
		return
	}
	token := hex.EncodeToString(raw)
	s.worldDownloadsMu.Lock()
	s.pruneWorldDownloadsLocked()
	s.worldDownloads[token] = &worldDownloadTicket{
		worldID: worldID, actor: actor, created: time.Now(),
	}
	s.worldDownloadsMu.Unlock()
	for _, baseFile := range record.BaseFiles {
		c.SendMessage(proto.Build(proto.TypeWorldDownloadFile,
			worldID, baseFile.Path, strconv.Itoa(baseFile.Size)))
	}
	c.SendMessage(proto.Build(proto.TypeWorldDownloadReady,
		worldID, token, strconv.FormatInt(info.Size(), 10),
		strconv.Itoa(len(record.BaseFiles))))
}

func (s *Server) pruneWorldDownloadsLocked() {
	cutoff := time.Now().Add(-2 * time.Minute)
	for token, ticket := range s.worldDownloads {
		if ticket.created.Before(cutoff) {
			delete(s.worldDownloads, token)
		}
	}
}

func (s *Server) serveWorldDownTCP(conn transport.Conn, token string) {
	if len(token) != 32 {
		return
	}
	s.worldDownloadsMu.Lock()
	s.pruneWorldDownloadsLocked()
	ticket := s.worldDownloads[token]
	delete(s.worldDownloads, token)
	s.worldDownloadsMu.Unlock()
	if ticket == nil {
		return
	}
	file, _, err := s.worlds.Store().OpenBase(ticket.worldID)
	if err != nil {
		return
	}
	defer file.Close()

	start := time.Now()
	var sent int64
	limitBps := 2 * 1048576.0
	if value := os.Getenv("BZM_SAVE_LIMIT_MBPS"); value != "" {
		if parsed, err := strconv.ParseFloat(value, 64); err == nil && parsed > 0 {
			limitBps = parsed * 1048576
		}
	}
	buf := make([]byte, saveChunkSize)
	for index := 0; ; index++ {
		n, readErr := file.Read(buf)
		if n > 0 {
			msg := proto.Build(proto.TypeWorldData, strconv.Itoa(index),
				base64.RawURLEncoding.EncodeToString(buf[:n]))
			if err := conn.WriteMessage(msg); err != nil {
				return
			}
			sent += int64(n)
			want := time.Duration(float64(sent) / limitBps * float64(time.Second))
			if delay := want - time.Since(start); delay > 0 {
				time.Sleep(delay)
			}
		}
		if readErr == io.EOF {
			break
		}
		if readErr != nil {
			return
		}
	}
	_ = conn.WriteMessage(proto.Build(proto.TypeWorldDataEnd))
}

func persistentIdentity(c *hub.Client) (identity.ID, bool) {
	id, err := identity.Parse(c.PersistentID)
	if err != nil {
		return "", false
	}
	// A legacy client may arrive without an identity and report one via
	// IDENTITY. Once that fallback has participated in world state, lock it:
	// changing it later would orphan creator/member/coordinator ownership.
	c.PersistentIDLocked = true
	return id, true
}

func (s *Server) worldError(c *hub.Client, operation, code string) {
	c.SendMessage(proto.Build(proto.TypeWorldError, operation, code))
}

func sendError(c room.Sender, code string, details ...string) {
	if c == nil || code == "" {
		return
	}
	args := make([]string, 0, 1+len(details))
	args = append(args, code)
	args = append(args, details...)
	c.SendMessage(proto.Build(proto.TypeError, args...))
}

func roomErrorCode(err error, fallback string) string {
	switch {
	case errors.Is(err, room.ErrRoomFull):
		return proto.ErrorRoomFull
	case errors.Is(err, room.ErrRoomExists):
		return proto.ErrorRoomIDInUse
	case errors.Is(err, room.ErrNoRoomID):
		return proto.ErrorRoomIDEmpty
	case errors.Is(err, room.ErrNotMember):
		return proto.ErrorRoomNotJoined
	case errors.Is(err, room.ErrNoPending):
		return proto.ErrorRoomRequestNotFound
	default:
		return fallback
	}
}

func worldErrorCode(err error) string {
	switch {
	case errors.Is(err, worldstore.ErrNotFound):
		return "not_found"
	case errors.Is(err, worldmanager.ErrNotMember), errors.Is(err, world.ErrNotMember):
		return "not_member"
	case errors.Is(err, worldmanager.ErrNotCreator):
		return "not_creator"
	case errors.Is(err, worldmanager.ErrTransferRequired):
		return "transfer_required"
	case errors.Is(err, worldmanager.ErrNotReady):
		return "not_ready"
	case errors.Is(err, worldmanager.ErrActive):
		return "already_active"
	case errors.Is(err, worldmanager.ErrNotCoordinator):
		return "not_coordinator"
	case errors.Is(err, world.ErrForbidden):
		return "forbidden"
	case errors.Is(err, world.ErrActiveCoordinator):
		return "coordinator_active"
	case errors.Is(err, worldmanager.ErrWorldLimit):
		return "world_limit"
	case errors.Is(err, world.ErrFull):
		return "session_full"
	case errors.Is(err, world.ErrInvalidRecord), errors.Is(err, world.ErrInvalidTransition),
		errors.Is(err, worldmanager.ErrInvalidInput), errors.Is(err, worldstore.ErrInvalidID):
		return "invalid_state"
	case errors.Is(err, worldstore.ErrBaseTooLarge), errors.Is(err, worldstore.ErrBaseIncomplete):
		return "invalid_import"
	default:
		return "internal_error"
	}
}

// validContainerMessage keeps malformed container traffic off the room
// broadcast path. The server does not interpret inventory state; it only
// validates the shape that every current client understands.
func validContainerMessage(msg proto.Message) bool {
	shortID := func(value string) bool {
		return value != "" && len(value) <= 128
	}
	shortSlot := func(value string) bool {
		return len(value) <= 64
	}
	techType := func(value string) bool {
		index, err := strconv.Atoi(value)
		return err == nil && index >= 0
	}
	switch msg.Type {
	case proto.TypeContMove:
		return len(msg.Args) == 3 && shortID(msg.Arg(0)) &&
			shortID(msg.Arg(1)) && techType(msg.Arg(2))
	case proto.TypeContTake:
		return len(msg.Args) == 2 && shortID(msg.Arg(0)) && shortID(msg.Arg(1))
	case proto.TypeContEquip:
		return len(msg.Args) == 4 && shortID(msg.Arg(0)) && shortID(msg.Arg(1)) &&
			techType(msg.Arg(2)) && shortID(msg.Arg(3)) && shortSlot(msg.Arg(3))
	case proto.TypeContUnequip:
		return len(msg.Args) == 3 && shortID(msg.Arg(0)) && shortID(msg.Arg(1)) &&
			shortID(msg.Arg(2)) && shortSlot(msg.Arg(2))
	case proto.TypeContSync:
		if len(msg.Args) < 4 || !shortID(msg.Arg(0)) || !shortID(msg.Arg(1)) {
			return false
		}
		index, errIndex := strconv.Atoi(msg.Arg(2))
		count, errCount := strconv.Atoi(msg.Arg(3))
		payload := len(msg.Args) - 4
		if errIndex != nil || errCount != nil ||
			count < 1 || count > 256 || index < 0 || index >= count ||
			payload%3 != 0 || payload/3 > 8 {
			return false
		}
		for i := 4; i+2 < len(msg.Args); i += 3 {
			if !shortID(msg.Arg(i)) || !techType(msg.Arg(i+1)) ||
				!shortSlot(msg.Arg(i+2)) {
				return false
			}
		}
		return true
	default:
		return false
	}
}

func (s *Server) handleVehHealth(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 2 {
		return
	}
	if !s.canPublishVehicleMotion(c, msg.Arg(0)) {
		return
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	c.Room.Broadcast(proto.Build(proto.TypeVehHealth, args...), c.PlayerID)
}

// handleEnt：世界实体（载具）位姿同步。同房间转发；playerId 用服务器记的。
// 客户端把 ENT 放进了不可靠通道（裸 UDP，seq != 0）→ 用 sendLossy 发。
func (s *Server) handleEnt(c *hub.Client, msg proto.Message, seq uint32) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	if !s.canPublishVehicleMotion(c, msg.Arg(0)) {
		return
	}
	if p := s.worldPersistence; p != nil && msg.Arg(8) == "1" && p.isActive(c.Room.ID) && s.inWorld[c] {
		actor, ok := persistentIdentity(c) // membership and driver checked above
		if !ok {
			return
		}
		if err := p.observeDriverMotion(c.Room.ID, actor, msg); err != nil {
			log.Printf("[车辆] 保存主舱位置失败 uid=%s: %v", msg.Arg(0), err)
			s.worldError(c, "vehicle", "state_write_failed")
			return
		}
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeEnt, args...)
	if seq != 0 {
		s.sendLossy(c, seq, out)
		return
	}
	c.Room.Broadcast(out, c.PlayerID)
}

// handleBase：基地快照（整个 Base 的 protobuf）。同房间转发。
func (s *Server) handleBase(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 2 {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := s.requireLease(c, "base:"+msg.Arg(0))
		if !ok {
			return
		}
		if err := s.worldPersistence.applyBase(c.Room.ID, actor, true, msg.Args); err != nil {
			log.Printf("[世界] 基地快照写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeBase, args...)
	s.broadcastArtifact(c.Room, "base:"+msg.Arg(0), true, out, c.PlayerID)
}

// handleBaseGone：基地被拆空删掉了。同房间转发。
func (s *Server) handleBaseGone(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := s.requireLease(c, "base:"+msg.Arg(0))
		if !ok {
			return
		}
		if err := s.worldPersistence.applyBase(c.Room.ID, actor, false, msg.Args); err != nil {
			log.Printf("[世界] 基地删除写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
		if err := s.worldPersistence.applyBaseRemovalDelta(
			c.Room.ID, actor, msg.Arg(0),
		); err != nil {
			log.Printf("[世界] 实体级基地删除写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeBaseGone, args...)
	s.broadcastArtifact(c.Room, "base:"+msg.Arg(0), false, out, c.PlayerID)
}

// handleBuilding：“正在建造”心跳。C→S 无参数 → 转发 S→C: BUILDING <playerId>。
func (s *Server) handleBuilding(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil {
		return
	}
	out := proto.Build(proto.TypeBuilding, strconv.Itoa(c.PlayerID))
	c.Room.Broadcast(out, c.PlayerID)
}

// handleGhost：半成品（未完成建造）ghost 快照。同房间转发。
// 注意不能用 handleBase —— 它把转发的 type 写死成 TypeBase 了（会把 GHOST 变成 14 个参数的 BASE）。
func (s *Server) handleGhost(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := s.requireLease(c, "ghost:"+msg.Arg(0))
		if !ok {
			return
		}
		if err := s.worldPersistence.applyGhost(c.Room.ID, actor, true, msg.Args); err != nil {
			log.Printf("[世界] 半成品建造写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeGhost, args...)
	s.broadcastArtifact(c.Room, "ghost:"+msg.Arg(0), true, out, c.PlayerID)
}

// handleGhostGone：半成品没了（造完/拆掉）。同房间转发。
func (s *Server) handleGhostGone(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := s.requireLease(c, "ghost:"+msg.Arg(0))
		if !ok {
			return
		}
		if err := s.worldPersistence.applyGhost(c.Room.ID, actor, false, msg.Args); err != nil {
			log.Printf("[世界] 半成品删除写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeGhostGone, args...)
	s.broadcastArtifact(c.Room, "ghost:"+msg.Arg(0), false, out, c.PlayerID)
}

// handleHand：手持道具 TechType 的同步，同房间转发。
func (s *Server) handleHand(c *hub.Client, msg proto.Message, seq uint32) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	if !s.inWorld[c] && s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		return
	}

	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeHand, args...)
	if seq != 0 {
		s.sendLossy(c, seq, out)
		return
	}
	c.Room.Broadcast(out, c.PlayerID)
}

// ---------------- 世界物品 ----------------

// handleItemPick：有人捡起了地上的物品（uid）。同房间转发，playerId 用服务器记的。
func (s *Server) handleItemPick(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 || msg.Arg(0) == "" {
		return
	}
	out := proto.Build(proto.TypeItemPick, strconv.Itoa(c.PlayerID), msg.Arg(0))
	c.Room.Broadcast(out, c.PlayerID)
}

// handleItemDrop：有人丢下了物品（uid + techType + 位姿）。同房间转发。
func (s *Server) handleItemDrop(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 9 || msg.Arg(0) == "" {
		return
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeItemDrop, args...)
	c.Room.Broadcast(out, c.PlayerID)
}

// handleRespawn：玩家当前的复活点（房主死亡后会复活到的地方）。同房间转发。
func (s *Server) handleRespawn(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 3 {
		return
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	c.Room.Broadcast(proto.Build(proto.TypeRespawn, args...), c.PlayerID)
}

// handlePStat：玩家血量/食物/水/氧气。同房间转发，带服务器记的 playerId。
func (s *Server) handlePStat(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 8 {
		return
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypePStat, args...)
	c.Room.Broadcast(out, c.PlayerID)
}

// handleTruckIn：玩家是否在海蛟号里（uid 或 "-"）。同房间转发，带服务器记的 playerId。
func (s *Server) handleTruckIn(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || len(msg.Args) < 1 {
		return
	}
	out := proto.Build(proto.TypeTruckIn, strconv.Itoa(c.PlayerID), msg.Arg(0))
	c.Room.Broadcast(out, c.PlayerID)
}

// ---------------- 房间 ----------------

func (s *Server) handleRoomCreate(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 {
		return
	}
	if c.Room != nil {
		sendError(c, proto.ErrorAlreadyInRoom)
		return
	}

	// 参数：<房间名> <人数上限> <加入方式> <是否公开> <存档名>
	// 房间 id 由服务器分配（短码），客户端不用给。
	name := msg.Arg(0)
	limit, err := msg.IntArg(1)
	if err != nil {
		sendError(c, proto.ErrorRoomMaxPlayersInvalid)
		return
	}
	if limit < minPlayers || limit > maxPlayers {
		sendError(c, proto.ErrorRoomMaxPlayersRange)
		return
	}

	mode := room.JoinMode(msg.Arg(2))
	if mode != room.JoinOpen && mode != room.JoinApply {
		mode = room.JoinOpen
	}
	public := msg.BoolArg(3)
	saveName := msg.Arg(4)

	id := s.newRoomID()
	if name == "" {
		name = id // 没填房间名就用 id 当名字
	}

	r, err := s.reg.Create(id, name, c.Name, saveName, c.PlayerID, limit, mode, public, c)
	if err != nil {
		sendError(c, roomErrorCode(err, proto.ErrorRoomCreateFailed))
		return
	}
	r.Icons = msg.Arg(5) // 存档小图标（SavedSeatruck,SavedSnowfox,SavedExo）
	c.Room = r

	c.SendMessage(proto.Build(proto.TypeRoomCreated, r.ID))
	log.Printf("[建房] %s 建了房间 %q（上限 %d 人，%s，%s）",
		c.Name, id, limit, mode, publicWord(public))
}

func (s *Server) handleRoomList(c *hub.Client, msg proto.Message) {
	search := msg.Arg(0)

	if search != "" {
		// 按 id 精确搜：公开不公开都能搜到 —— 不公开的房间就是靠这个进的
		if r, ok := s.reg.Get(search); ok {
			c.SendMessage(s.roomItemLine(r.Info()))
		}
		c.SendMessage(proto.Build(proto.TypeRoomListEnd))
		return
	}

	// 不带搜索词：只列公开的房间；选了存档的房间要等存档上传完才出现
	for _, info := range s.reg.List() {
		if !info.Public {
			continue
		}
		if !s.roomListReady(info.ID, info.SaveName) {
			continue
		}
		c.SendMessage(s.roomItemLine(info))
	}
	c.SendMessage(proto.Build(proto.TypeRoomListEnd))
}

// roomListReady：房间能不能在大厅里显示 —— 选了存档的要等上传完成（新游戏直接可以）。
func (s *Server) roomListReady(id, saveName string) bool {
	if saveName == "" {
		return true
	}
	s.saveMu.Lock()
	defer s.saveMu.Unlock()
	sv := s.saves[id]
	return sv != nil && sv.ready
}

// handleRoomMeta：房主发来的存档描述 + 存档截图（screenshot.jpg 的 base64）。
func (s *Server) handleRoomMeta(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) || len(msg.Args) < 2 {
		return
	}
	r.SaveDesc = msg.Arg(0)
	if msg.Arg(1) != "-" {
		r.IconB64 = msg.Arg(1)
	}
}

// handleRoomPeek：进房间之前先看房间里的成员名字（详情页用）。
func (s *Server) handleRoomPeek(c *hub.Client, msg proto.Message) {
	id := msg.Arg(0)
	r, ok := s.reg.Get(id)
	if !ok {
		sendError(c, proto.ErrorRoomNotFound, id)
		return
	}
	for _, m := range r.Members() {
		c.SendMessage(proto.Build(proto.TypeRoomPeekMember,
			strconv.Itoa(m.PlayerID), m.Name, boolWord(m.IsHost)))
	}
	icon := r.IconB64
	if icon == "" {
		icon = "-"
	}
	c.SendMessage(proto.Build(proto.TypeRoomPeekIcon, id, icon))
	c.SendMessage(proto.Build(proto.TypeRoomPeekEnd, id))
}

func (s *Server) handleRoomJoin(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 {
		return
	}
	if c.Room != nil {
		sendError(c, proto.ErrorAlreadyInRoom)
		return
	}

	id := msg.Arg(0)
	r, ok := s.reg.Get(id)
	if !ok {
		sendError(c, proto.ErrorRoomNotFound, id)
		return
	}

	// 申请制：进队列，等房主点
	if r.JoinMode == room.JoinApply {
		if err := r.AddPending(c.PlayerID, c.Name, c); err != nil {
			sendError(c, roomErrorCode(err, proto.ErrorRoomActionFailed))
			return
		}
		c.PendingRoom = r
		c.SendMessage(proto.Build(proto.TypeRoomPending, id))
		r.SendTo(r.HostID, proto.Build(proto.TypeRoomApply, strconv.Itoa(c.PlayerID), c.Name))
		log.Printf("[申请] %s 申请加入 %q", c.Name, id)
		return
	}

	// 直接加入
	if err := r.AddMember(c.PlayerID, c.Name, c, false); err != nil {
		sendError(c, roomErrorCode(err, proto.ErrorRoomActionFailed))
		return
	}
	c.Room = r
	c.SendMessage(joinedLine(r, c.PlayerID))
	r.Broadcast(proto.Build(proto.TypeRoomMember, strconv.Itoa(c.PlayerID), c.Name), c.PlayerID)
	log.Printf("[加入] %s 进入房间 %q（%d/%d）", c.Name, id, r.Count(), r.MaxPlayers)

	// 房间里已经有存档的话，告诉新来的人
	s.notifySave(r, c)
}

func (s *Server) handleRoomApprove(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) {
		sendError(c, proto.ErrorRoomHostRequired)
		return
	}

	targetID, err := msg.IntArg(0)
	if err != nil {
		return
	}

	p, err := r.TakePending(targetID)
	if err != nil {
		sendError(c, roomErrorCode(err, proto.ErrorRoomActionFailed))
		return
	}

	// 这个人可能早就掉线了（申请还留着）—— 别把幽灵加进房间
	if cl, ok := s.clientOf(p.PlayerID); !ok || cl == nil {
		sendError(c, proto.ErrorRoomApplicantOffline, p.Name)
		r.RemovePending(p.PlayerID)
		return
	}

	if err := r.AddMember(p.PlayerID, p.Name, p.Sender, false); err != nil {
		sendError(p.Sender, roomErrorCode(err, proto.ErrorRoomActionFailed))
		return
	}

	// 让被批准的那个人知道自己进去了
	if cl, ok := s.clientOf(p.PlayerID); ok {
		cl.Room = r
		cl.PendingRoom = nil
	}
	p.Sender.SendMessage(joinedLine(r, p.PlayerID))
	r.Broadcast(proto.Build(proto.TypeRoomMember, strconv.Itoa(p.PlayerID), p.Name), p.PlayerID)

	if cl, ok := s.clientOf(p.PlayerID); ok {
		s.notifySave(r, cl)
	}

	log.Printf("[批准] %s 加入房间 %q（%d/%d）", p.Name, r.ID, r.Count(), r.MaxPlayers)
}

func (s *Server) handleRoomReject(c *hub.Client, msg proto.Message) {
	r := c.Room
	if r == nil || !r.IsHost(c.PlayerID) {
		sendError(c, proto.ErrorRoomHostRequired)
		return
	}

	targetID, err := msg.IntArg(0)
	if err != nil {
		return
	}

	p, err := r.TakePending(targetID)
	if err != nil {
		sendError(c, roomErrorCode(err, proto.ErrorRoomActionFailed))
		return
	}
	sendError(p.Sender, proto.ErrorRoomJoinRejected)
	log.Printf("[拒绝] %s 的申请", p.Name)
}

func (s *Server) handleRoomInfo(c *hub.Client) {
	r := c.Room
	if r == nil {
		sendError(c, proto.ErrorRoomNotJoined)
		return
	}

	info := r.Info()
	c.SendMessage(proto.Build(proto.TypeRoomInfoLine,
		info.ID, info.Name,
		strconv.Itoa(info.Count), strconv.Itoa(info.MaxPlayers),
		string(info.JoinMode), boolWord(info.Public), info.SaveName,
		strconv.Itoa(info.HostID)))

	for _, m := range r.Members() {
		c.SendMessage(proto.Build(proto.TypeRoomMember, strconv.Itoa(m.PlayerID), m.Name))
	}

	// 申请队列只有房主看得到
	if r.IsHost(c.PlayerID) {
		for _, p := range r.PendingList() {
			c.SendMessage(proto.Build(proto.TypeRoomApply, strconv.Itoa(p.PlayerID), p.Name))
		}
	}

	c.SendMessage(proto.Build(proto.TypeRoomInfoEnd))
}

func (s *Server) handleRoomLeave(c *hub.Client) {
	if c.Room == nil {
		return
	}
	s.leaveRoom(c, "left the room")
}

func (s *Server) handleRoomDissolve(c *hub.Client) {
	r := c.Room
	if r == nil {
		return
	}
	if !r.IsHost(c.PlayerID) {
		sendError(c, proto.ErrorRoomHostRequired)
		return
	}
	if s.worldRuntime.isManaged(r.ID) {
		// Legacy room commands must not silently defeat durable World close
		// semantics by triggering a coordinator handoff.
		s.handleWorldClose(c, proto.Message{Args: []string{r.ID}})
		return
	}
	s.leaveRoom(c, "the host dissolved the room")
}

// leaveRoom 让一个人退出房间；如果他是房主，整个房间解散。
func (s *Server) leaveRoom(c *hub.Client, why string) {
	r := c.Room
	if r == nil {
		return
	}
	delete(s.inWorld, c)
	worldBacked := s.worldRuntime.isManaged(r.ID)
	if worldBacked {
		if actor, err := identity.Parse(c.PersistentID); err == nil {
			s.revokeClientWorldAuthority(r.ID, actor, c.PlayerID)
		}
		if s.worldPersistence != nil {
			s.worldPersistence.forgetPlayer(r.ID, c.PlayerID)
		}
	}

	wasHost, _ := r.RemoveMember(c.PlayerID)
	c.Room = nil

	if wasHost {
		if worldBacked && s.worlds != nil {
			if s.handoffRuntimeWorld(r, c) {
				return
			}
			if _, err := s.worlds.SuspendIfActive(r.ID); err != nil {
				log.Printf("[世界] 运行时房间解散后冻结 %s 失败: %v", r.ID, err)
			}
			s.revokeWorldScopeAuthority(r.ID)
			if s.worldPersistence != nil {
				s.worldPersistence.finish(r.ID)
			}
		}
		// 房主走了 → 房间解散。
		// 房主自己也发一份：这样客户端不管"是不是我解散的"，统一处理 ROOM_DISSOLVED 就行。
		msg := proto.Build(proto.TypeRoomDissolved, why)
		c.SendMessage(msg)
		r.Broadcast(msg, 0)
		s.reg.Remove(r.ID)
		if worldBacked {
			s.worldRuntime.forget(r.ID)
		}
		s.clearRoomRefs(r)
		s.dropSave(r.ID)
		delete(s.containerSyncs, r.ID)
		delete(s.energySyncs, r.ID)
		log.Printf("[解散] 房间 %q（%s）", r.ID, why)
		return
	}

	r.Broadcast(proto.Build(proto.TypeRoomLeft, strconv.Itoa(c.PlayerID), c.Name), 0)
	log.Printf("[离开] %s 退出房间 %q", c.Name, r.ID)
}

// clearRoomRefs 把所有还指着这个房间的客户端解绑。
func (s *Server) clearRoomRefs(r *room.Room) {
	s.mu.Lock()
	targets := make([]*hub.Client, 0, len(s.clients))
	for _, cl := range s.clients {
		targets = append(targets, cl)
	}
	s.mu.Unlock()

	for _, cl := range targets {
		if cl.Room == r {
			cl.Room = nil
		}
	}
}

// handleInWorld：客户端加载完存档、真正进入世界时发来 → 告诉房间里其他人
func (s *Server) handleInWorld(c *hub.Client) {
	if c.PlayerID == 0 || c.Room == nil {
		return
	}
	s.inWorld[c] = true
	if s.worldPersistence != nil {
		for _, message := range s.worldPersistence.durableCatchUpMessages(
			c.Room.ID, c.PlayerID,
		) {
			c.SendMessage(message)
		}
	}
	out := proto.Build(proto.TypeInWorld, strconv.Itoa(c.PlayerID), c.Name)
	c.Room.Broadcast(out, c.PlayerID)
}

// ---------------- 聊天 ----------------

func (s *Server) handleChat(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 {
		return
	}
	if c.Room == nil {
		sendError(c, proto.ErrorRoomNotJoined)
		return
	}

	text := msg.Arg(0)
	if text == "" {
		return
	}

	out := proto.Build(proto.TypeChat, strconv.Itoa(c.PlayerID), c.Name, text)
	c.Room.Broadcast(out, 0) // 包括自己：客户端直接显示就行
}

// ---------------- 小工具 ----------------

func (s *Server) clientOf(playerID int) (*hub.Client, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	c, ok := s.clients[playerID]
	return c, ok
}

func (s *Server) roomItemLine(i room.Info) []byte {
	// 存档状态：有没有上传完 / 大小 / 文件数
	s.saveMu.Lock()
	sv := s.saves[i.ID]
	ready, total, files := false, 0, 0
	if sv != nil {
		ready = sv.ready
		total = sv.total
		files = len(sv.files)
	}
	s.saveMu.Unlock()

	return proto.Build(proto.TypeRoomItem,
		i.ID, i.Name,
		strconv.Itoa(i.Count), strconv.Itoa(i.MaxPlayers),
		string(i.JoinMode), boolWord(i.Public), i.SaveName,
		i.HostName, i.Icons, boolWord(ready), strconv.Itoa(total), strconv.Itoa(files),
		i.SaveDesc)
}

func joinedLine(r *room.Room, selfID int) []byte {
	return proto.Build(proto.TypeRoomJoined,
		r.ID, strconv.Itoa(selfID),
		strconv.Itoa(r.HostID), r.HostName,
		strconv.Itoa(r.Count()), strconv.Itoa(r.MaxPlayers))
}

func boolWord(b bool) string {
	if b {
		return "1"
	}
	return "0"
}

func publicWord(b bool) string {
	if b {
		return "Public"
	}
	return "Private"
}
