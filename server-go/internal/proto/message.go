package proto

import (
	"fmt"
	"net/url"
	"strconv"
	"strings"
)

// 消息类型。协议是"一行一条"，第一个词是类型，后面是参数：
//
//	<TYPE> <arg1> <arg2> ...
//
// 所有参数都会做 URL 编码（见 Build）—— 因为名字、房间名、聊天内容
// 都可能有空格甚至换行，不编码就会把"空格分隔"的行格式撑破。
// 两边用同一套：C# 是 Uri.EscapeDataString，Go 是 url.PathEscape。
const (
	// ProtocolVersion is bumped whenever a client/server wire contract changes
	// incompatibly. Version 1.0 requires an exact match before a playerId is
	// assigned or any room/world state can be read.
	ProtocolVersion = 4

	// 连接与身份
	TypeHello            = "HELLO"             // C→S: HELLO <名字> [持久 identity] <protocolVersion>
	TypeWelcome          = "WELCOME"           // S→C: WELCOME <临时 playerId> [服务器确认的持久 identity] <protocolVersion>
	TypeRename           = "RENAME"            // C→S: RENAME <新名字>（Steam 昵称晚于插件加载才拿到时用）
	TypeIdentity         = "IDENTITY"          // C→S：旧客户端在 HELLO 后补报稳定身份；新客户端联网前已选定
	TypeError            = "ERROR"             // S→C: ERROR <原因>（给客户端看的）
	TypeProtocolRejected = "PROTOCOL_REJECTED" // S→C: <code> <clientVersion> <serverVersion>

	// 位置
	TypePos            = "POS"              // 双向: POS <playerId> <x> <y> <z> <yaw>
	TypeEntityCells    = "ENTITY_CELLS"     // C→S: <container|energy> [uid x y z]... (最多 8 个)
	TypeEntityLoaded   = "ENTITY_LOADED"    // C→S: <container|energy|base|ghost> <uid>...（该玩家当前激活的完整集合）
	TypeCreaturePatch  = "CREATURE_PATCH"   // requestId, uid, field/value pairs
	TypeCreatureResult = "CREATURE_RESULT"  // requestId, uid, outcome
	TypeWorldRepairReq = "WORLD_REPAIR_REQ" // worldId, entity
	TypeEntityFields   = "ENTITY_FIELDS"    // C→S: <kind> <uid> <field> <value>...；S→C 在前面加 playerId
	TypeEntityRemove   = "ENTITY_REMOVE"    // C→S: <kind> <uid>；S→C 在前面加 playerId
	TypeEntityBaseline = "ENTITY_BASELINE"  // C→S: <base64 lines>；仅协调者提交，只补 server 缺失字段，绝不覆盖已有权威值
	TypePlayerState    = "PLAYER_STATE"     // C→S: <base64 personal inventory/equipment/vitals>

	// 动画参数（动作同步）
	// 双向: ANIM <playerId> <名字=值> <名字=值> ...
	// 只发"变了的"（delta）；值统一用字符串，接收端按参数类型解析
	TypeAnim = "ANIM"

	// 手持道具（模型）
	// 双向: HAND <playerId> <TechType 名字或空>
	TypeHand = "HAND"

	// Animator Trigger：双向: ANIMTRIG <playerId> <name 或 #hash>
	TypeAnimTrig = "ANIMTRIG"

	// 世界实体（载具位姿）：双向: ENT <playerId> <uid> <x> <y> <z> <qx> <qy> <qz> <qw>
	TypeEnt = "ENT"

	// 世界容器
	// C→S 不带 playerId，S→C 由服务器加在第一位，防止客户端冒充。
	// CONT_MOVE 把物品放进 ItemsContainer：<itemUid> <containerUid> <techType>
	// CONT_TAKE 从 ItemsContainer 拿走：<itemUid> <containerUid>
	// CONT_EQUIP 安装到装备槽：<itemUid> <equipmentUid> <techType> <slot>
	// CONT_UNEQUIP 从装备槽卸下：<itemUid> <equipmentUid> <slot>
	TypeContMove    = "CONT_MOVE"
	TypeContTake    = "CONT_TAKE"
	TypeContEquip   = "CONT_EQUIP"
	TypeContUnequip = "CONT_UNEQUIP"

	// 容器完整快照（可靠、分块）：
	// <containerUid> <generation> <chunkIndex> <chunkCount> [itemUid techType slot]...
	// 一个块最多 8 件物品；空容器也有一个不含物品的块。
	TypeContSync      = "CONT_SYNC"
	TypeContSyncBegin = "CONT_SYNC_BEGIN" // 仅房主：<generation>；服务器开始暂存容器增量
	TypeContSyncEnd   = "CONT_SYNC_END"   // 仅房主：<generation>；服务器落盘后广播分块、END 与暂存增量

	// EnergyMixin 电池槽：
	// ENERGY_SET   <ownerUid> <componentIndex> <batteryUid> <techType> <charge 0..1>
	// ENERGY_CLEAR <ownerUid> <componentIndex>
	// ENERGY_SNAPSHOT <generation> <ownerUid> <componentIndex> <batteryUid|""> <techType> <charge>
	// ENERGY_SYNC_BEGIN/END 与容器快照相同，由房主发起并在落盘后公布。
	TypeEnergySet       = "ENERGY_SET"
	TypeEnergyClear     = "ENERGY_CLEAR"
	TypeEnergySnapshot  = "ENERGY_SNAPSHOT"
	TypeEnergySyncBegin = "ENERGY_SYNC_BEGIN"
	TypeEnergySyncEnd   = "ENERGY_SYNC_END"

	// 主机权威的世界状态表（基地运行、时间剧情、生物）：
	// C→S 只允许房主：WORLD_SET <domain> <key> <value> / WORLD_REMOVE <domain> <key>
	// S→C 在前面加 hostPlayerId。
	TypeWorldSet    = "WORLD_SET"
	TypeWorldRemove = "WORLD_REMOVE"
	TypeWorldBatch  = "WORLD_BATCH" // C→S: <base64 lines>，一批 world.set/remove 原子提交

	// 持久联机世界管理
	TypeWorldCreate             = "WORLD_CREATE" // C→S: <name> <max> [open|apply] [public 0|1]
	TypeWorldCreated            = "WORLD_CREATED"
	TypeWorldList               = "WORLD_LIST" // C→S: [worldId exact search]
	TypeWorldItem               = "WORLD_ITEM" // S→C: includes policy and actor access state
	TypeWorldListEnd            = "WORLD_LIST_END"
	TypeWorldOpen               = "WORLD_OPEN"
	TypeWorldJoin               = "WORLD_JOIN" // C→S: <worldId>；加入成员并进入同一 Session
	TypeWorldJoinPending        = "WORLD_JOIN_PENDING"
	TypeWorldJoinAccepted       = "WORLD_JOIN_ACCEPTED"
	TypeWorldJoinRejected       = "WORLD_JOIN_REJECTED"
	TypeWorldOpened             = "WORLD_OPENED"
	TypeWorldCoordinator        = "WORLD_COORDINATOR" // S→C: <worldId> <newPid> <identity> <epoch> <name>
	TypeWorldClose              = "WORLD_CLOSE"
	TypeWorldClosed             = "WORLD_CLOSED"
	TypeWorldLeaveRoom          = "WORLD_LEAVE_ROOM"       // C→S: <worldId>
	TypeWorldLeft               = "WORLD_LEFT"             // S→C: <worldId>
	TypeWorldTransferCreator    = "WORLD_TRANSFER_CREATOR" // C→S: <worldId> <identity>
	TypeWorldDelete             = "WORLD_DELETE"
	TypeWorldDeleted            = "WORLD_DELETED"
	TypeWorldRestore            = "WORLD_RESTORE"
	TypeWorldRestored           = "WORLD_RESTORED"
	TypeWorldError              = "WORLD_ERROR"
	TypeWorldImportBegin        = "WORLD_IMPORT_BEGIN"     // C→S: <worldId> <gzipBytes> <fileCount>
	TypeWorldImportFile         = "WORLD_IMPORT_FILE"      // C→S: <worldId> <relativePath> <originalSize>
	TypeWorldImportMeta         = "WORLD_IMPORT_META"      // C→S: <worldId> <saveSummary> <iconsCsv> <screenshotBase64> <hostName>
	TypeWorldImportReady        = "WORLD_IMPORT_READY_REQ" // C→S: <worldId>
	TypeWorldImportTicket       = "WORLD_IMPORT_READY"     // S→C: <worldId> <token>
	TypeWorldImportDone         = "WORLD_IMPORT_DONE"      // S→C: <worldId> <baseSaveId>
	TypeWorldDownloadReq        = "WORLD_DOWNLOAD_REQ"     // C→S: <worldId>
	TypeWorldIconReq            = "WORLD_ICON_REQ"         // C→S: <worldId>
	TypeWorldIcon               = "WORLD_ICON"             // S→C: <worldId> <screenshotBase64|->
	TypeWorldDownloadFile       = "WORLD_DOWNLOAD_FILE"    // S→C: <worldId> <relativePath> <originalSize>
	TypeWorldDownloadReady      = "WORLD_DOWNLOAD_READY"   // S→C: <worldId> <token> <gzipBytes> <fileCount>
	TypeWorldData               = "WDATA"                  // TCP 下载：<chunkIndex> <base64>
	TypeWorldDataEnd            = "WDATA_END"
	TypeWorldRestoreReq         = "WORLD_RESTORE_REQ"          // C→S: <worldId>
	TypeWorldRestoreBegin       = "WORLD_RESTORE_BEGIN"        // S→C: <worldId> <revision> <entityCount>
	TypeWorldRestoreCont        = "WORLD_RESTORE_CONTAINER"    // S→C: <worldId> <revision> <uid> <chunk> <count> [item tech slot]...
	TypeWorldRestoreSet         = "WORLD_RESTORE_SET"          // S→C: <worldId> <revision> <domain> <key> <exists> <value>
	TypeWorldRestoreEnergy      = "WORLD_RESTORE_ENERGY"       // S→C: <worldId> <revision> <owner> <index> <exists> <battery> <tech> <charge>
	TypeWorldRestoreBase        = "WORLD_RESTORE_BASE"         // S→C: <worldId> <revision> <present> <base args...>
	TypeWorldRestoreBaseDelta   = "WORLD_RESTORE_BASE_DELTA"   // S→C: <worldId> <revision> <present> <base delta args...>
	TypeWorldRestoreGhost       = "WORLD_RESTORE_GHOST"        // S→C: <worldId> <revision> <present> <ghost args...>
	TypeWorldRestoreEntity      = "WORLD_RESTORE_ENTITY"       // S→C: <worldId> <revision> <kind> <uid> <present> <field> <value>...
	TypeWorldRestorePlayerState = "WORLD_RESTORE_PLAYER_STATE" // S→C: <worldId> <revision> <present> <base64 state>
	TypeWorldRestoreEnd         = "WORLD_RESTORE_END"          // S→C: <worldId> <revision>
	TypeWorldMembersReq         = "WORLD_MEMBERS_REQ"          // C→S: <worldId>
	TypeWorldMember             = "WORLD_MEMBER"               // S→C: <worldId> <identity> <role> <online 0|1>
	TypeWorldMembersEnd         = "WORLD_MEMBERS_END"          // S→C: <worldId>
	TypeWorldMemberKick         = "WORLD_MEMBER_KICK"          // C→S: <worldId> <identity>
	TypeWorldMemberApprove      = "WORLD_MEMBER_APPROVE"       // C→S: <worldId> <identity>
	TypeWorldMemberReject       = "WORLD_MEMBER_REJECT"        // C→S: <worldId> <identity>
	TypeWorldApplicant          = "WORLD_APPLICANT"            // S→C: <worldId> <identity>
	TypeWorldApplicantDecided   = "WORLD_APPLICANT_DECIDED"    // S→C: <worldId> <identity> <accepted|rejected>
	TypeWorldMemberUpdated      = "WORLD_MEMBER_UPDATED"       // S→C: <worldId> <identity> <role>

	// 短生命周期实体编辑权。只在当前 World Session 内有效，不写入 journal。
	TypeLeaseAcquire = "LEASE_ACQUIRE" // C→S: <requestId> <entity> <kind> <ttlMs>
	TypeLeaseRenew   = "LEASE_RENEW"   // C→S: <requestId> <entity> <ttlMs>
	TypeLeaseRelease = "LEASE_RELEASE" // C→S: <entity>
	TypeLeaseGranted = "LEASE_GRANTED" // S→C: <requestId> <entity> <expiresUnixMs>
	TypeLeaseDenied  = "LEASE_DENIED"  // S→C: <requestId> <entity> <code>
	// 实体 AI 模拟权。与资源 lease 分开；runtime 状态不写 journal。
	TypeSimAcquire = "SIM_ACQUIRE" // C→S: <requestId> <entity> <transient|exclusive> <ttlMs>
	TypeSimRenew   = "SIM_RENEW"   // C→S: <requestId> <entity> <ttlMs>
	TypeSimRelease = "SIM_RELEASE" // C→S: <entity>
	TypeSimGranted = "SIM_GRANTED" // S→C: <requestId> <entity> <expiresUnixMs> <epoch>
	TypeSimDenied  = "SIM_DENIED"  // S→C: <requestId> <entity> <code>
	TypeSimChanged = "SIM_CHANGED" // S→C: <entity> <ownerPid> <ownerIdentity> <kind> <epoch>

	TypeVehHealth = "VEHH" // 载具耐久：C→S: <uid> <healthFraction>；S→C 前面加 <playerId>

	// 基地快照：双向: BASE <playerId> <key> <base64 protobuf>
	TypeBase = "BASE"
	// 实体级基地变化：C→S 不带 playerId；S→C 在第一位加 playerId。
	// <key> <pos7> <shape3> <offset3> <anchor3> <base64 cells>
	TypeBaseDelta = "BASE_DELTA"

	// 基地被拆空删掉：双向: BASEGONE <playerId> <key>
	TypeBaseGone = "BASEGONE"

	// 半成品（未完成建造）ghost 快照：双向: GHOST <playerId> <key> <techType> <amount> <pos...> <targetBaseKey> <ghostB64> <ghostBaseB64>
	TypeGhost = "GHOST"
	// 半成品没了（造完/拆掉）：双向: GHOSTGONE <playerId> <key>
	TypeGhostGone = "GHOSTGONE"

	// “正在建造”心跳：S→C: BUILDING <playerId>（C→S 无参数）
	TypeBuilding = "BUILDING"

	// 世界物品：有人捡起/丢下了一个 Pickupable（按 UniqueIdentifier.Id）
	// C→S: ITEM_PICK <uid>                     S→C: ITEM_PICK <playerId> <uid>
	// C→S: ITEM_DROP <uid> <techType> <x y z> <qx qy qz qw>   S→C 前面加 <playerId>
	TypeItemPick = "ITEM_PICK"
	TypeItemDrop = "ITEM_DROP"

	// 玩家在海蛟号里（乘客/司机）：C→S: TRUCK_IN <uid|->
	// S→C: TRUCK_IN <playerId> <uid|->
	// uid 是玩家所在车厢的 UniqueIdentifier.Id，"-" = 不在海蛟号里
	TypeTruckIn = "TRUCK_IN"

	// 玩家状态（血量/食物/水/氧气/体温）：C→S: PSTAT <hp> <maxhp> <food> <water> <o2> <maxo2> <bodyheat> <maxbodyheat>
	// S→C 前面加 <playerId>
	TypePStat = "PSTAT"

	// 玩家死亡后的复活点（GetRespawnPosition）：C→S: RESPAWN <x> <y> <z> <hasBed>
	// S→C 前面加 <playerId>；hasBed 沿用客户端已发布的 0/1 参数。
	TypeRespawn = "RESPAWN"

	// 房间
	TypeRoomCreate     = "ROOM_CREATE"      // C→S: <id> <房间名> <人数上限> <加入方式> <是否公开> <存档名>
	TypeRoomCreated    = "ROOM_CREATED"     // S→C: <id>
	TypeRoomList       = "ROOM_LIST"        // C→S: <搜索词，可为空>
	TypeRoomItem       = "ROOM_ITEM"        // S→C: <id> <房间名> <人数> <上限> <加入方式> <是否公开> <存档名>
	TypeRoomListEnd    = "ROOM_LIST_END"    // S→C: （无参数）
	TypeRoomPeek       = "ROOM_PEEK"        // C→S: <roomId>（详情页要成员名字）
	TypeRoomPeekMember = "ROOM_PEEK_MEMBER" // S→C: <playerId> <名字> <是否房主>
	TypeRoomPeekEnd    = "ROOM_PEEK_END"    // S→C: <roomId>
	TypeRoomMeta       = "ROOM_META"        // C→S: <存档描述> <照片base64 | ->
	TypeRoomPeekIcon   = "ROOM_PEEK_ICON"   // S→C: <roomId> <照片base64 | ->
	TypeRoomsChanged   = "ROOMS_CHANGED"    // S→C 广播：房间列表变了（存档上传完了）
	TypeRoomJoin       = "ROOM_JOIN"        // C→S: <id>
	TypeRoomJoined     = "ROOM_JOINED"      // S→C: <id> <自己的playerId> <房主id> <房主名> <人数> <上限>
	TypeRoomPending    = "ROOM_PENDING"     // S→C: 你的申请已发给房主，等批准
	TypeRoomApply      = "ROOM_APPLY"       // S→C: <playerId> <名字>  （只有房主收得到）
	TypeRoomApprove    = "ROOM_APPROVE"     // C→S: <playerId>
	TypeRoomReject     = "ROOM_REJECT"      // C→S: <playerId>
	TypeRoomLeave      = "ROOM_LEAVE"       // C→S: （无参数）
	TypeRoomLeft       = "ROOM_LEFT"        // S→C: <playerId> <名字>（广播给房间内其他人）
	TypeRoomInfo       = "ROOM_INFO"        // C→S: （无参数）
	TypeRoomInfoLine   = "ROOM_INFO_LINE"   // S→C: <id> <房间名> <人数> <上限> <加入方式> <是否公开> <存档名> <房主id>
	TypeRoomMember     = "ROOM_MEMBER"      // S→C: <playerId> <名字>
	TypeRoomInfoEnd    = "ROOM_INFO_END"    // S→C: （无参数）
	TypeRoomDissolve   = "ROOM_DISSOLVE"    // C→S: （只有房主能发）
	TypeRoomDissolved  = "ROOM_DISSOLVED"   // S→C: <原因>

	// 玩家真正进了世界（存档加载完/出生完）：S→C 房间广播 INWORLD <playerId> <名字>
	TypeInWorld = "INWORLD"
	// 聊天
	// 存档传输（M4.5）
	TypeSaveBegin = "SAVE_BEGIN" // C→S: <总字节> <文件数>        仅房主，开始上传
	TypeSaveFile  = "SAVE_FILE"  // C→S: <相对路径> <大小>        上传清单（每个文件一行）
	TypeSaveChunk = "SAVE_CHUNK" // C→S: <序号> <base64>          上传的数据块 / S→C 下发同一格式
	TypeSaveEnd   = "SAVE_END"   // C→S: （无参数）                上传结束
	TypeSaveReady = "SAVE_READY" // S→C: <总字节> <文件数>        存档就绪（广播给房间成员）
	TypeSaveReq   = "SAVE_REQ"   // C→S: （无参数）                客户端要清单
	TypeSaveInfo  = "SAVE_INFO"  // S→C: <总字节> <文件数>
	TypeSaveGet   = "SAVE_GET"   // C→S: <起始块> <数量>          客户端要一段数据

	TypeChat = "CHAT" // C→S: <文本>   /   S→C: <playerId> <名字> <文本>
)

// Message 是一条解析后的消息。
type Message struct {
	Type string   // 类型，比如 "POS"
	Args []string // 参数（已经 URL 解码过）
}

// Build 把一条消息编成线上格式："TYPE arg1 arg2 ..."（不含结尾换行）。
func Build(typ string, args ...string) []byte {
	var sb strings.Builder
	sb.WriteString(typ)
	for _, a := range args {
		sb.WriteByte(' ')
		sb.WriteString(url.PathEscape(a))
	}
	return []byte(sb.String())
}

// Parse 把一行（不含结尾换行）解析成 Message。
//
// 注意：这里用 strings.Split 而不是 strings.Fields —— 差别很关键。
//
//	Fields 会把连续空格"折叠"掉，
//	于是**空参数会凭空消失**。
//	比如房间名是空字符串时发出来是 "ROOM_CREATE test  4 open 1"（两个空格），
//	Fields 切出来是 [ROOM_CREATE, test, 4, open, 1] —— 位置全错，
//	服务器去解析"人数上限"那个位置，拿到的是别的东西。
//
//	Split 保留空字段：[ROOM_CREATE, test, "", 4, open, 1] —— 位置是对的。
//
// 代价是不接受"多余空格"，但这两端都是我们自己生成的、永远是单空格。
func Parse(line string) (Message, error) {
	if line == "" {
		return Message{}, fmt.Errorf("空消息")
	}

	parts := strings.Split(line, " ")
	m := Message{Type: parts[0], Args: make([]string, 0, len(parts)-1)}
	for _, f := range parts[1:] {
		a, err := url.PathUnescape(f)
		if err != nil {
			a = f // 解不开就原样保留，不因为一个坏字段丢掉整条消息
		}
		m.Args = append(m.Args, a)
	}
	return m, nil
}

// Arg 取第 i 个参数（越界返回空串，不会 panic）。
func (m Message) Arg(i int) string {
	if i < 0 || i >= len(m.Args) {
		return ""
	}
	return m.Args[i]
}

// IntArg 取第 i 个参数当整数。
func (m Message) IntArg(i int) (int, error) {
	s := m.Arg(i)
	n, err := strconv.Atoi(s)
	if err != nil {
		return 0, fmt.Errorf("第 %d 个参数不是整数: %q", i+1, s)
	}
	return n, nil
}

// BoolArg 取第 i 个参数当布尔（"1"/"true" 为真）。
func (m Message) BoolArg(i int) bool {
	s := m.Arg(i)
	return s == "1" || s == "true" || s == "TRUE"
}
