package proto

// Stable server-to-client ERROR codes. Clients localize by code; details, when
// present, are arguments rather than English sentences embedded in the code.
const (
	ErrorProtocolInvalid = "protocol_invalid"

	ErrorAlreadyInRoom         = "already_in_room"
	ErrorRoomMaxPlayersInvalid = "room_max_players_invalid"
	ErrorRoomMaxPlayersRange   = "room_max_players_range"
	ErrorRoomFull              = "room_full"
	ErrorRoomIDInUse           = "room_id_in_use"
	ErrorRoomIDEmpty           = "room_id_empty"
	ErrorRoomNotFound          = "room_not_found"
	ErrorRoomHostRequired      = "room_host_required"
	ErrorRoomRequestNotFound   = "room_request_not_found"
	ErrorRoomApplicantOffline  = "room_applicant_disconnected"
	ErrorRoomJoinRejected      = "room_join_rejected"
	ErrorRoomNotJoined         = "room_not_joined"
	ErrorRoomCreateFailed      = "room_create_failed"
	ErrorRoomActionFailed      = "room_action_failed"

	ErrorSaveTooLarge     = "save_too_large"
	ErrorSaveSizeMismatch = "save_size_mismatch"
	ErrorSaveNotReady     = "save_not_ready"
)
