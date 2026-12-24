// Package room 管理房间：谁在哪个房间、谁能进来、消息发给谁。
//
// 这一层**游戏无关** —— 它只知道"房间/成员/上限/申请"，不知道深海迷航是什么。
// 换游戏做联机，这层能原样搬走。
package room

import (
	"errors"
	"sort"
	"sync"
	"time"
)

// JoinMode 是加入方式。
type JoinMode string

const (
	JoinOpen  JoinMode = "open"  // 直接加入
	JoinApply JoinMode = "apply" // 要向房主申请，等批准
)

// 错误。
var (
	ErrRoomFull   = errors.New("Room is full")
	ErrRoomExists = errors.New("Room ID is already in use")
	ErrNoRoomID   = errors.New("Room ID cannot be empty")
	ErrHostLeave  = errors.New("The host left; the room was dissolved")
	ErrNotMember  = errors.New("You are not in this room")
	ErrNoPending  = errors.New("No such request")
)

// Sender 是"能往某个玩家推一条消息"的东西。
// 用接口而不是具体连接类型，这样 room 包不需要知道 hub / transport。
type Sender interface {
	SendMessage(msg []byte)
}

// Member 是一个房间成员。
type Member struct {
	PlayerID int
	Name     string
	Sender   Sender
	IsHost   bool
}

// Info 是房间的摘要（给"房间列表"用）。
type Info struct {
	ID         string
	Name       string
	SaveName   string
	HostID     int
	HostName   string
	Icons      string // 存档里有什么：逗号分隔的 icon key（SavedSeatruck,SavedSnowfox,SavedExo）
	SaveDesc   string // 跟游戏存档列表一样的描述（生存 · 6 小时 · 日期）
	MaxPlayers int
	Count      int
	JoinMode   JoinMode
	Public     bool
}

// Pending 是一个待批准的加入申请。
type Pending struct {
	PlayerID int
	Name     string
	Sender   Sender
}

// Room 是一个房间。
//
// ID / Name / SaveName / HostID / MaxPlayers / JoinMode / Public 在创建后就不变了，
// 所以可以放心地从别的 goroutine 读；members 和 pending 会变，必须拿锁。
type Room struct {
	ID         string
	Name       string
	SaveName   string
	HostID     int
	HostName   string
	Icons      string
	SaveDesc   string
	IconB64    string // 存档截图（screenshot.jpg）的 base64；新游戏没有
	MaxPlayers int
	JoinMode   JoinMode
	Public     bool
	CreatedAt  time.Time

	mu      sync.RWMutex
	members map[int]*Member
	pending map[int]*Pending
}

func newRoom(id, name, hostName, saveName string, hostID, maxPlayers int, mode JoinMode, public bool) *Room {
	return &Room{
		ID:         id,
		Name:       name,
		SaveName:   saveName,
		HostID:     hostID,
		HostName:   hostName,
		MaxPlayers: maxPlayers,
		JoinMode:   mode,
		Public:     public,
		CreatedAt:  time.Now(),
		members:    make(map[int]*Member),
		pending:    make(map[int]*Pending),
	}
}

// ---------------- 成员 ----------------

// AddMember 把人加进房间（房主自己算第一个成员）。
func (r *Room) AddMember(playerID int, name string, sender Sender, isHost bool) error {
	r.mu.Lock()
	defer r.mu.Unlock()

	if len(r.members) >= r.MaxPlayers {
		return ErrRoomFull
	}
	r.members[playerID] = &Member{PlayerID: playerID, Name: name, Sender: sender, IsHost: isHost}
	delete(r.pending, playerID) // 申请过的话，批准后就不用留在队列里了
	return nil
}

// RemoveMember 把一个人移出房间。返回他被移除前是不是房主。
func (r *Room) RemoveMember(playerID int) (wasHost bool, ok bool) {
	r.mu.Lock()
	defer r.mu.Unlock()

	m, exists := r.members[playerID]
	if !exists {
		return false, false
	}
	delete(r.members, playerID)
	delete(r.pending, playerID)
	return m.IsHost, true
}

// IsHost 判断是不是房主。
func (r *Room) IsHost(playerID int) bool {
	r.mu.RLock()
	defer r.mu.RUnlock()
	m, ok := r.members[playerID]
	return ok && m.IsHost
}

// TransferHost moves live fan-out authority to an existing member. Durable
// creator/world permissions are intentionally outside room.Room.
func (r *Room) TransferHost(playerID int) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	target, exists := r.members[playerID]
	if !exists {
		return false
	}
	for _, member := range r.members {
		member.IsHost = member.PlayerID == playerID
	}
	r.HostID = playerID
	r.HostName = target.Name
	return true
}

// HasMember 判断某人在不在房间里。
func (r *Room) HasMember(playerID int) bool {
	r.mu.RLock()
	defer r.mu.RUnlock()
	_, ok := r.members[playerID]
	return ok
}

// Count 当前人数。
func (r *Room) Count() int {
	r.mu.RLock()
	defer r.mu.RUnlock()
	return len(r.members)
}

// Members 返回成员快照（按 playerId 排序）。
func (r *Room) Members() []Member {
	r.mu.RLock()
	defer r.mu.RUnlock()

	out := make([]Member, 0, len(r.members))
	for _, m := range r.members {
		out = append(out, *m)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].PlayerID < out[j].PlayerID })
	return out
}

// ---------------- 申请 ----------------

// AddPending 记一个待批准的申请。
func (r *Room) AddPending(playerID int, name string, sender Sender) error {
	r.mu.Lock()
	defer r.mu.Unlock()

	if len(r.members) >= r.MaxPlayers {
		return ErrRoomFull
	}
	if _, ok := r.members[playerID]; ok {
		return ErrNotMember // 已经在房间里了，不用申请
	}
	r.pending[playerID] = &Pending{PlayerID: playerID, Name: name, Sender: sender}
	return nil
}

// TakePending 取出一个申请（批准/拒绝时用），取到就把它从队列里删掉。
func (r *Room) TakePending(playerID int) (*Pending, error) {
	r.mu.Lock()
	defer r.mu.Unlock()

	p, ok := r.pending[playerID]
	if !ok {
		return nil, ErrNoPending
	}
	delete(r.pending, playerID)
	return p, nil
}

// RemovePending 把一条申请从队列里拿掉（申请人掉线时用）。
func (r *Room) RemovePending(playerID int) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	_, ok := r.pending[playerID]
	if ok {
		delete(r.pending, playerID)
	}
	return ok
}

// PendingList 申请队列快照。
func (r *Room) PendingList() []Pending {
	r.mu.RLock()
	defer r.mu.RUnlock()

	out := make([]Pending, 0, len(r.pending))
	for _, p := range r.pending {
		out = append(out, *p)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].PlayerID < out[j].PlayerID })
	return out
}

// ---------------- 聊/广播 ----------------

// Broadcast 把一条消息发给房间内所有人（exceptID != 0 时跳过那个人）。
func (r *Room) Broadcast(msg []byte, exceptID int) {
	r.mu.RLock()
	targets := make([]*Member, 0, len(r.members))
	for id, m := range r.members {
		if exceptID != 0 && id == exceptID {
			continue
		}
		targets = append(targets, m)
	}
	r.mu.RUnlock()

	for _, m := range targets {
		if m.Sender != nil {
			m.Sender.SendMessage(msg)
		}
	}
}

// SendTo 给房间内某一个人发消息。
func (r *Room) SendTo(playerID int, msg []byte) {
	r.mu.RLock()
	m, ok := r.members[playerID]
	r.mu.RUnlock()
	if ok && m.Sender != nil {
		m.Sender.SendMessage(msg)
	}
}

// ---------------- 摘要 ----------------

// Info 返回房间摘要。
func (r *Room) Info() Info {
	r.mu.RLock()
	defer r.mu.RUnlock()
	return Info{
		ID:         r.ID,
		Name:       r.Name,
		SaveName:   r.SaveName,
		HostID:     r.HostID,
		HostName:   r.HostName,
		Icons:      r.Icons,
		SaveDesc:   r.SaveDesc,
		MaxPlayers: r.MaxPlayers,
		Count:      len(r.members),
		JoinMode:   r.JoinMode,
		Public:     r.Public,
	}
}

// ---------------- 房间表 ----------------

// Registry 是所有房间的表。
type Registry struct {
	mu    sync.RWMutex
	rooms map[string]*Room
}

func NewRegistry() *Registry {
	return &Registry{rooms: make(map[string]*Room)}
}

// Create 新建一个房间（房主自动成为第一个成员）。
func (rg *Registry) Create(id, name, hostName, saveName string, hostID, maxPlayers int, mode JoinMode, public bool, hostSender Sender) (*Room, error) {
	if id == "" {
		return nil, ErrNoRoomID
	}

	rg.mu.Lock()
	defer rg.mu.Unlock()

	if _, exists := rg.rooms[id]; exists {
		return nil, ErrRoomExists
	}

	r := newRoom(id, name, hostName, saveName, hostID, maxPlayers, mode, public)
	r.members[hostID] = &Member{PlayerID: hostID, Name: hostName, Sender: hostSender, IsHost: true}
	rg.rooms[id] = r
	return r, nil
}

// Get 查一个房间。
func (rg *Registry) Get(id string) (*Room, bool) {
	rg.mu.RLock()
	defer rg.mu.RUnlock()
	r, ok := rg.rooms[id]
	return r, ok
}

// Remove 删掉一个房间。
func (rg *Registry) Remove(id string) {
	rg.mu.Lock()
	defer rg.mu.Unlock()
	delete(rg.rooms, id)
}

// List 返回所有房间的摘要（按创建时间排序）。
func (rg *Registry) List() []Info {
	rg.mu.RLock()
	rooms := make([]*Room, 0, len(rg.rooms))
	for _, r := range rg.rooms {
		rooms = append(rooms, r)
	}
	rg.mu.RUnlock()

	sort.Slice(rooms, func(i, j int) bool {
		if rooms[i].CreatedAt.Equal(rooms[j].CreatedAt) {
			return rooms[i].ID < rooms[j].ID
		}
		return rooms[i].CreatedAt.Before(rooms[j].CreatedAt)
	})

	out := make([]Info, 0, len(rooms))
	for _, r := range rooms {
		out = append(out, r.Info())
	}
	return out
}

// Count 房间总数。
func (rg *Registry) Count() int {
	rg.mu.RLock()
	defer rg.mu.RUnlock()
	return len(rg.rooms)
}
