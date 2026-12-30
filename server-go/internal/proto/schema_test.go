package proto

import (
	"errors"
	"strings"
	"testing"
)

func TestClientSchemaCoversEveryInboundDispatchType(t *testing.T) {
	expected := []string{
		TypeHello, TypeRename, TypeIdentity, TypePos,
		TypeEntityCells, TypeEntityLoaded, TypeEntityFields, TypeEntityRemove,
		TypeEntityBaseline, TypePlayerState,
		TypeAnim, TypeHand, TypeAnimTrig, TypeEnt, TypeVehHealth,
		TypeContMove, TypeContTake, TypeContEquip, TypeContUnequip, TypeContSync,
		TypeContSyncBegin, TypeContSyncEnd,
		TypeEnergySet, TypeEnergyClear, TypeEnergySnapshot,
		TypeEnergySyncBegin, TypeEnergySyncEnd,
		TypeWorldSet, TypeWorldRemove, TypeWorldBatch,
		TypeWorldCreate, TypeWorldList, TypeWorldOpen, TypeWorldJoin,
		TypeWorldClose, TypeWorldLeaveRoom, TypeWorldTransferCreator,
		TypeWorldDelete, TypeWorldRestore,
		TypeWorldImportBegin, TypeWorldImportFile, TypeWorldImportMeta,
		TypeWorldImportReady, TypeWorldDownloadReq, TypeWorldIconReq,
		TypeWorldRestoreReq, TypeWorldRepairReq, TypeCreaturePatch, TypeWorldMembersReq,
		TypeWorldMemberKick, TypeWorldMemberApprove, TypeWorldMemberReject,
		TypeLeaseAcquire, TypeLeaseRenew, TypeLeaseRelease,
		TypeSimAcquire, TypeSimRenew, TypeSimRelease,
		TypeBase, TypeBaseDelta, TypeBaseGone, TypeGhost, TypeGhostGone,
		TypeBuilding, TypeItemPick, TypeItemDrop, TypeTruckIn, TypePStat,
		TypeRespawn, TypeRoomCreate, TypeRoomList, TypeRoomPeek, TypeRoomMeta,
		TypeRoomJoin, TypeRoomLeave, TypeRoomApprove, TypeRoomReject,
		TypeRoomInfo, TypeRoomDissolve, TypeChat, TypeInWorld,
		TypeSaveBegin, TypeSaveFile, TypeSaveChunk, TypeSaveEnd,
		TypeSaveReq, TypeSaveGet, "PING",
	}
	for _, typ := range expected {
		if _, ok := clientMessageShapes[typ]; !ok {
			t.Errorf("inbound dispatch type %q has no schema", typ)
		}
	}
	if len(clientMessageShapes) != len(expected) {
		t.Fatalf("schema has %d types, audit expects %d",
			len(clientMessageShapes), len(expected))
	}
}

func TestEveryClientShapeAcceptsBoundaryAndRejectsMalformedFrames(t *testing.T) {
	for typ, shape := range clientMessageShapes {
		t.Run(typ+"/valid-minimum", func(t *testing.T) {
			args := make([]string, shape.minArgs)
			for index := range args {
				args[index] = "1"
			}
			if err := ValidateClientMessage(Message{Type: typ, Args: args}); err != nil {
				t.Fatalf("minimum frame rejected: %v", err)
			}
		})

		if shape.maxArgs > 0 {
			t.Run(typ+"/too-many", func(t *testing.T) {
				args := make([]string, shape.maxArgs+1)
				for index := range args {
					args[index] = "1"
				}
				err := ValidateClientMessage(Message{Type: typ, Args: args})
				if !errors.Is(err, ErrInvalidArgumentCount) {
					t.Fatalf("too many args error = %v", err)
				}
			})
		}
		if shape.minArgs > 0 {
			t.Run(typ+"/too-few", func(t *testing.T) {
				args := make([]string, shape.minArgs-1)
				err := ValidateClientMessage(Message{Type: typ, Args: args})
				if !errors.Is(err, ErrInvalidArgumentCount) {
					t.Fatalf("too few args error = %v", err)
				}
			})
		}
		if len(shape.required) > 0 {
			t.Run(typ+"/required-empty", func(t *testing.T) {
				args := make([]string, shape.minArgs)
				for index := range args {
					args[index] = "1"
				}
				args[shape.required[0]] = ""
				err := ValidateClientMessage(Message{Type: typ, Args: args})
				if !errors.Is(err, ErrRequiredArgument) {
					t.Fatalf("empty required arg error = %v", err)
				}
			})
		}
		if shape.maxArgs > 0 {
			t.Run(typ+"/oversized-arg", func(t *testing.T) {
				size := shape.minArgs
				if size == 0 {
					size = 1
				}
				args := make([]string, size)
				for index := range args {
					args[index] = "1"
				}
				args[len(args)-1] = strings.Repeat("x", MaxArgumentBytes+1)
				err := ValidateClientMessage(Message{Type: typ, Args: args})
				if !errors.Is(err, ErrArgumentTooLong) {
					t.Fatalf("oversized arg error = %v", err)
				}
			})
		}
	}
}

func TestVariableLengthSchemasRejectUnevenGroups(t *testing.T) {
	tests := []Message{
		{Type: TypeEntityCells, Args: []string{"container", "uid", "1", "2"}},
		{Type: TypeContSync, Args: []string{"uid", "gen", "0", "1", "item", "42"}},
		{Type: TypeEntityFields, Args: []string{"fire", "uid", "health"}},
		{
			Type: TypeEntityFields,
			Args: []string{"fire", "uid", "health", "1", "trailing"},
		},
	}
	for _, msg := range tests {
		err := ValidateClientMessage(msg)
		if !errors.Is(err, ErrInvalidArgumentCount) {
			t.Errorf("%s %v error = %v", msg.Type, msg.Args, err)
		}
	}
}

func TestLegitimateOptionalEmptyArgumentsRemainAllowed(t *testing.T) {
	for _, msg := range []Message{
		{Type: TypeHello, Args: []string{"Legacy", ""}},
		{Type: TypeHand, Args: []string{""}},
		{Type: TypeRoomList, Args: []string{""}},
		{Type: TypeWorldList, Args: []string{"", "mine"}},
		{Type: TypeRoomCreate, Args: []string{"", "4", "open", "1", "", ""}},
		{
			Type: TypeContSync,
			Args: []string{"uid", "gen", "0", "1", "item", "42", ""},
		},
	} {
		if err := ValidateClientMessage(msg); err != nil {
			t.Errorf("%s rejected legitimate empty arg: %v", msg.Type, err)
		}
	}
}

func TestRespawnSchemaMatchesPublishedHasBedFlag(t *testing.T) {
	valid := Message{
		Type: TypeRespawn,
		Args: []string{"-176.9", "-5.9", "-489.1", "1"},
	}
	if err := ValidateClientMessage(valid); err != nil {
		t.Fatalf("published RESPAWN wire shape rejected: %v", err)
	}

	legacy := Message{
		Type: TypeRespawn,
		Args: []string{"-176.9", "-5.9", "-489.1"},
	}
	if err := ValidateClientMessage(legacy); !errors.Is(err, ErrInvalidArgumentCount) {
		t.Fatalf("legacy three-arg RESPAWN error = %v", err)
	}
}

func TestUnknownClientTypeIsRejected(t *testing.T) {
	if err := ValidateClientMessage(Message{Type: "NOT_A_MESSAGE"}); !errors.Is(err, ErrUnknownClientMessage) {
		t.Fatalf("unknown error = %v", err)
	}
}
