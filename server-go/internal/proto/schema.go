package proto

import (
	"errors"
	"fmt"
)

const (
	// MaxArgumentBytes leaves enough room for a 256 KiB encoded baseline
	// (base64 expands to roughly 350 KiB) while still bounding every decoded
	// parameter. The transport separately limits the complete line.
	MaxArgumentBytes = 384 * 1024
)

var (
	ErrUnknownClientMessage = errors.New("unknown client message")
	ErrInvalidArgumentCount = errors.New("invalid client argument count")
	ErrArgumentTooLong      = errors.New("client argument is too long")
	ErrRequiredArgument     = errors.New("required client argument is empty")
)

type clientShape struct {
	minArgs    int
	maxArgs    int
	strideFrom int
	strideSize int
	required   []int
}

func exactArgs(count int, required ...int) clientShape {
	return clientShape{
		minArgs: count, maxArgs: count, required: required,
	}
}

func rangeArgs(minimum, maximum int, required ...int) clientShape {
	return clientShape{
		minArgs: minimum, maxArgs: maximum, required: required,
	}
}

func strideArgs(minimum, maximum, from, size int, required ...int) clientShape {
	return clientShape{
		minArgs: minimum, maxArgs: maximum,
		strideFrom: from, strideSize: size, required: required,
	}
}

// clientMessageShapes is the single inbound wire contract. Handlers still
// validate semantic values (coordinates, enums, identities), but malformed
// frame shapes are rejected before dispatch so no handler can accidentally
// reinterpret a missing or trailing empty argument.
var clientMessageShapes = map[string]clientShape{
	TypeHello:          rangeArgs(1, 3),
	TypeRename:         exactArgs(1, 0),
	TypeIdentity:       exactArgs(1, 0),
	TypePos:            strideArgs(5, 11, 5, 6, 0, 1, 2, 3),
	TypeEntityCells:    strideArgs(5, 33, 1, 4, 0),
	TypeEntityLoaded:   rangeArgs(1, 513, 0),
	TypeEntityFields:   rangeArgs(4, 34, 0, 1),
	TypeEntityRemove:   exactArgs(2, 0, 1),
	TypeEntityBaseline: exactArgs(1, 0),
	TypePlayerState:    exactArgs(1, 0),
	TypeAnim:           rangeArgs(1, 512),
	TypeHand:           exactArgs(1),
	TypeAnimTrig:       exactArgs(1, 0),
	TypeEnt:            exactArgs(9, 0),
	TypeVehHealth:      exactArgs(3, 0, 1, 2),

	TypeContMove:      exactArgs(3, 0, 1, 2),
	TypeContTake:      exactArgs(2, 0, 1),
	TypeContEquip:     exactArgs(4, 0, 1, 2, 3),
	TypeContUnequip:   exactArgs(3, 0, 1, 2),
	TypeContSync:      strideArgs(4, 28, 4, 3, 0, 1, 2, 3),
	TypeContSyncBegin: exactArgs(1, 0),
	TypeContSyncEnd:   exactArgs(1, 0),

	TypeEnergySet:       exactArgs(5, 0, 1, 2, 4),
	TypeEnergyClear:     exactArgs(2, 0, 1),
	TypeEnergySnapshot:  exactArgs(6, 0, 1, 2, 5),
	TypeEnergySyncBegin: exactArgs(1, 0),
	TypeEnergySyncEnd:   exactArgs(1, 0),

	TypeWorldSet:    exactArgs(3, 0, 1),
	TypeWorldRemove: exactArgs(2, 0, 1),
	TypeWorldBatch:  exactArgs(1, 0),

	TypeWorldCreate:          rangeArgs(2, 4, 0, 1),
	TypeWorldList:            rangeArgs(0, 2),
	TypeWorldOpen:            exactArgs(1, 0),
	TypeWorldJoin:            exactArgs(1, 0),
	TypeWorldClose:           exactArgs(1, 0),
	TypeWorldLeaveRoom:       exactArgs(1, 0),
	TypeWorldTransferCreator: exactArgs(2, 0, 1),
	TypeWorldDelete:          exactArgs(1, 0),
	TypeWorldRestore:         exactArgs(1, 0),
	TypeWorldImportBegin:     exactArgs(3, 0, 1, 2),
	TypeWorldImportFile:      exactArgs(3, 0, 1, 2),
	TypeWorldImportMeta:      exactArgs(5, 0),
	TypeWorldImportReady:     exactArgs(1, 0),
	TypeWorldDownloadReq:     exactArgs(1, 0),
	TypeWorldIconReq:         exactArgs(1, 0),
	TypeWorldRestoreReq:      exactArgs(1, 0),
	TypeWorldMembersReq:      exactArgs(1, 0),
	TypeWorldMemberKick:      exactArgs(2, 0, 1),
	TypeWorldMemberApprove:   exactArgs(2, 0, 1),
	TypeWorldMemberReject:    exactArgs(2, 0, 1),

	TypeLeaseAcquire:   exactArgs(4, 0, 1, 2, 3),
	TypeLeaseRenew:     exactArgs(3, 0, 1, 2),
	TypeLeaseRelease:   rangeArgs(1, 2, 0),
	TypeCreaturePatch:  strideArgs(4, 48, 2, 2, 0, 1),
	TypeWorldRepairReq: rangeArgs(2, 3, 0, 1),
	TypeSimAcquire:     exactArgs(4, 0, 1, 2, 3),
	TypeSimRenew:       exactArgs(3, 0, 1, 2),
	TypeSimRelease:     exactArgs(1, 0),

	TypeBase:      exactArgs(9, 0, 8),
	TypeBaseDelta: exactArgs(18, 0),
	TypeBaseGone:  exactArgs(1, 0),
	TypeGhost:     exactArgs(13, 0),
	TypeGhostGone: exactArgs(1, 0),
	TypeBuilding:  exactArgs(0),
	TypeItemPick:  exactArgs(1, 0),
	TypeItemDrop:  exactArgs(9, 0),
	TypeTruckIn:   exactArgs(1, 0),
	TypePStat:     exactArgs(8),
	TypeRespawn:   exactArgs(4),

	TypeRoomCreate:   exactArgs(6, 1),
	TypeRoomList:     exactArgs(1),
	TypeRoomPeek:     exactArgs(1, 0),
	TypeRoomMeta:     exactArgs(2, 1),
	TypeRoomJoin:     exactArgs(1, 0),
	TypeRoomLeave:    exactArgs(0),
	TypeRoomApprove:  exactArgs(1, 0),
	TypeRoomReject:   exactArgs(1, 0),
	TypeRoomInfo:     exactArgs(0),
	TypeRoomDissolve: exactArgs(0),
	TypeChat:         exactArgs(1, 0),
	TypeInWorld:      exactArgs(0),

	TypeSaveBegin: exactArgs(2, 0, 1),
	TypeSaveFile:  exactArgs(2, 0, 1),
	TypeSaveChunk: exactArgs(2, 0, 1),
	TypeSaveEnd:   exactArgs(0),
	TypeSaveReq:   exactArgs(0),
	TypeSaveGet:   exactArgs(2, 0, 1),

	// Heartbeat is intentionally a no-op application message.
	"PING": exactArgs(0),
}

// ValidateClientMessage checks only transport-safe frame shape. It does not
// replace handler-level value validation or authorization.
func ValidateClientMessage(msg Message) error {
	shape, ok := clientMessageShapes[msg.Type]
	if !ok {
		return fmt.Errorf("%w: %s", ErrUnknownClientMessage, msg.Type)
	}
	count := len(msg.Args)
	if count < shape.minArgs || count > shape.maxArgs {
		return fmt.Errorf("%w: %s has %d, want %d..%d",
			ErrInvalidArgumentCount, msg.Type, count, shape.minArgs, shape.maxArgs)
	}
	if shape.strideSize > 0 &&
		(count-shape.strideFrom)%shape.strideSize != 0 {
		return fmt.Errorf("%w: %s trailing group has uneven size",
			ErrInvalidArgumentCount, msg.Type)
	}
	if msg.Type == TypeEntityFields && count%2 != 0 {
		return fmt.Errorf("%w: ENTITY_FIELDS must contain field/value pairs",
			ErrInvalidArgumentCount)
	}
	for _, index := range shape.required {
		if index >= count || msg.Args[index] == "" {
			return fmt.Errorf("%w: %s arg %d",
				ErrRequiredArgument, msg.Type, index)
		}
	}
	for index, arg := range msg.Args {
		if len(arg) > MaxArgumentBytes {
			return fmt.Errorf("%w: %s arg %d has %d bytes",
				ErrArgumentTooLong, msg.Type, index, len(arg))
		}
	}
	return nil
}

// KnownClientMessages returns a copy for schema-audit tests and documentation.
func KnownClientMessages() []string {
	result := make([]string, 0, len(clientMessageShapes))
	for name := range clientMessageShapes {
		result = append(result, name)
	}
	return result
}
