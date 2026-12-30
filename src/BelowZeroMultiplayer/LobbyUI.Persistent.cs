using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// Persistent World transport/runtime pipeline. All visible lobby and room
    /// controls live in the original LobbyUI pages; this file intentionally
    /// contains no second UI tree.
    /// </summary>
    public partial class LobbyUI
    {
        private string _pendingWorldImportSlot;
        private string _pendingWorldImportID;
        private string _pendingNewGameWorldID;
        private string _adoptCurrentGameWorldID;
        private string _pendingWorldRestoreID;
        private ulong _worldRestoreRevision;
        private bool _worldResyncInFlight;
        private string _restoreReason = "entry";
        private int _restoreSequence;
        private static readonly int SyncPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        private static readonly WorldState.PluginWorldSyncLog SyncLog =
            new WorldState.PluginWorldSyncLog("BZM-SYNC", "sync-" + SyncPid);

        internal void TraceRestore(string stage, string reason)
        {
            SyncLog.Info("pid=" + SyncPid + " player=" + (MyIdGetter == null ? 0 : MyIdGetter())
                + " world=" + _worldSessionId + " seq=" + _restoreSequence
                + " stage=" + stage + " reason=" + reason);
        }
        private float _lastWorldRestoreCompletedAt = -10f;
        private float _lastRepairFallback = float.NegativeInfinity;
        private bool _repairWarningShown;
#if BZM_E2E
        private float _sampleTime;
        private int _sampleFrame;
        private int _worldResyncRequestedForTest;
        private int _worldResyncSentForTest;
        private int _worldResyncCompletedForTest;
        private int _worldResyncSuppressedForTest;
#endif
        private string _newGameCandidateSlot;
        private float _newGameCandidateSince;
        private float _newGameScanAt;
        private float _newGameSaveAt;
        private bool _newGameSaveRequested;
        private HashSet<string> _newGameBaseline;
        private byte[] _worldUploadBlob;
        private int _worldUploadNext;
        private int _worldUploadCount;
        private bool _worldUploadStarted;
        private string _lastCreatedWorldID;
#if BZM_E2E
        private bool _worldPreparedForTest;
#endif
        private string _worldDownloadID;
        private string _worldReadySlot;
        private string _downloadedWorldID;
        private string _downloadedWorldName;
        private int _downloadedWorldMax;
        private string _downloadedWorldMode;
        private bool _downloadedWorldPublic;
        private int _downloadedWorldHostPid;
        private volatile bool _worldDownloading;
        private volatile int _worldDownloadTotal;
        private volatile int _worldDownloadReceived;
        private volatile string _worldDownloadError;
        private volatile bool _worldDownloadRetryRequested;
        private int _worldDownloadAttempts;
        private string _worldSessionId;
        private int _worldCoordinatorPid;
        private int _pendingWorldCoordinatorPid;
        private readonly List<string> _worldDownloadPaths = new List<string>();
        private readonly List<int> _worldDownloadSizes = new List<int>();

        private string _pendingCreatedWorldName;
        private int _pendingCreatedWorldMax = 4;
        private string _pendingCreatedWorldJoinMode = "open";
        private bool _pendingCreatedWorldPublic;
        private string _pendingJoinWorldName;
        private int _pendingJoinWorldMax = 4;
        private string _pendingJoinWorldMode = "open";
        private bool _pendingJoinWorldPublic;

        public bool IsInWorldSession
        {
            get { return !string.IsNullOrEmpty(_worldSessionId); }
        }

        public bool IsWorldCoordinator(int playerId)
        {
            return IsInWorldSession && playerId != 0 && playerId == _worldCoordinatorPid;
        }

        public int SessionHostId
        {
            get
            {
                if (InRoom) return _roomHostId;
                return IsInWorldSession ? _worldCoordinatorPid : 0;
            }
        }

        public bool HasActiveSession { get { return InRoom || IsInWorldSession; } }
        public string WorldSessionId { get { return _worldSessionId ?? ""; } }
        public string LastCreatedWorldID { get { return _lastCreatedWorldID ?? ""; } }

#if BZM_E2E
        public bool IsWorldPreparedForTest { get { return _worldPreparedForTest; } }

        public bool CreateWorldForTest(string name, int maxPlayers, string slot)
        {
            if (Sender == null || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(slot))
                return false;
            return CreateWorldForTestInternal(name, maxPlayers, slot);
        }

        public bool CreateNewGameWorldForTest(string name, int maxPlayers)
        {
            if (Sender == null || string.IsNullOrEmpty(name)) return false;
            return CreateWorldForTestInternal(name, maxPlayers, null);
        }

        private bool CreateWorldForTestInternal(string name, int maxPlayers, string slot)
        {
            _lastCreatedWorldID = null;
            _worldPreparedForTest = false;
            _pendingWorldImportSlot = slot;
            _pendingWorldImportID = null;
            _pendingNewGameWorldID = null;
            _pendingCreatedWorldName = name;
            _pendingCreatedWorldMax = maxPlayers;
            _pendingCreatedWorldJoinMode = "open";
            _pendingCreatedWorldPublic = false;
            Sender("WORLD_CREATE", new[]
            {
                name, maxPlayers.ToString(), "open", "0",
            });
            return true;
        }

        public bool OpenWorldForTest(string worldID)
        {
            if (Sender == null || string.IsNullOrEmpty(worldID)) return false;
            Sender("WORLD_OPEN", new[] { worldID });
            return true;
        }

        public bool CloseWorldForTest()
        {
            if (!IsWorldCoordinator(MyId) || string.IsNullOrEmpty(_worldSessionId))
                return false;
            Sender("WORLD_CLOSE", new[] { _worldSessionId });
            return true;
        }

        public bool JoinWorldForTest(string worldID)
        {
            if (Sender == null || string.IsNullOrEmpty(worldID)) return false;
            Sender("WORLD_JOIN", new[] { worldID.Trim() });
            return true;
        }

        /// <summary>Test/UI-preview hook. Shows the same normal pages players use.</summary>
        public bool OpenWorldPageForPreview(bool createPage)
        {
            if (_panel == null) return false;
            SetOpen(true);
            if (createPage)
            {
                ShowPage(_createPage);
            }
            else
            {
                ShowPage(_lobbyPage);
                RequestRoomList(null);
            }
            return true;
        }

        public bool OpenDetailPageForPreview()
        {
            if (_panel == null) return false;
            SetOpen(true);
            _previewDetail = true;
            ShowRoomDetail(new RoomEntry
            {
                Id = "world_preview1234",
                Name = Loc.T("旧大厅房间详情", "Lobby room details"),
                Status = "OFFLINE",
                Count = 3,
                Max = 4,
                JoinMode = "apply",
                Public = true,
                Role = "",
                Access = "",
                CreatorIdentity = "anon:0000000000000000000000000000beef",
                BaseBytes = 28311552,
                BaseFiles = 42,
                LastPlayed = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                SaveSummary = Loc.T(
                    "生存  ·  17 小时 26 分钟  ·  4 September 2026 - 3:48 PM",
                    "Survival  ·  17 hours 26 minutes  ·  4 September 2026 - 3:48 PM"),
                SaveIcons = "SavedSeatruck,SavedSnowfox,SavedExo",
                CreatorName = "fophbigi",
            });
            _detailMemberEntries.Clear();
            _detailMemberEntries.Add(new DetailMemberEntry
            {
                Name = "fophbigi", Role = "creator", Online = true,
            });
            _detailMemberEntries.Add(new DetailMemberEntry
            {
                Name = Loc.T("匿名玩家 · 64955B", "Anonymous · 64955B"),
                Role = "member", Online = false,
            });
            RebuildDetailMemberRows();
            _detailPlayersLabel.text = Loc.T("玩家 ", "Players ") + "2/4";
            _hint.text = "";
            return true;
        }

        internal int WorldResyncRequestedForTest { get { return _worldResyncRequestedForTest; } }
        internal int WorldResyncSentForTest { get { return _worldResyncSentForTest; } }
        internal int WorldResyncCompletedForTest { get { return _worldResyncCompletedForTest; } }
        internal int WorldResyncSuppressedForTest { get { return _worldResyncSuppressedForTest; } }
#endif

        private RoomEntry FindLobbyEntry(string worldID)
        {
            for (int i = 0; i < _rooms.Count; i++)
                if (_rooms[i].Id == worldID) return _rooms[i];
            return null;
        }

        private static void UpdateLobbyAccess(
            RoomEntry entry, string role, string access)
        {
            if (entry == null) return;
            if (role != null) entry.Role = role;
            if (access != null) entry.Access = access;
        }

        private void OnWorldServerMessage(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "WORLD_CREATED":
                {
                    string worldID = msg.Arg(0);
                    _pendingWorldImportID = worldID;
                    _lastCreatedWorldID = worldID;
                    if (msg.Args.Length >= 6)
                    {
                        _pendingCreatedWorldName = msg.Arg(1);
                        _pendingCreatedWorldMax = msg.IntArg(3, 4);
                        _pendingCreatedWorldJoinMode = msg.Arg(4);
                        _pendingCreatedWorldPublic = msg.BoolArg(5);
                    }
#if BZM_E2E
                    _worldPreparedForTest = false;
#endif
                    if (!string.IsNullOrEmpty(_pendingWorldImportSlot))
                        StartWorldUpload(_pendingWorldImportSlot);
                    else
                        StartNewGameWorld(worldID);
                    break;
                }

                case "WORLD_ITEM":
                    if (msg.Args.Length >= 9)
                    {
                        string role = msg.Arg(9);
                        if (role == "admin" || role == "readonly") role = "member";
                        RoomEntry entry = new RoomEntry
                        {
                            Id = msg.Arg(0),
                            Name = msg.Arg(1),
                            Status = msg.Arg(2),
                            Count = msg.IntArg(3),
                            Max = msg.IntArg(4),
                            CreatorPid = msg.IntArg(5),
                            LastPlayed = ParseLong(msg.Arg(6)),
                            JoinMode = msg.Args.Length > 10 ? msg.Arg(10) : "open",
                            Public = msg.Args.Length > 11 && msg.BoolArg(11),
                            Role = role,
                            Access = msg.Args.Length > 12 ? msg.Arg(12) : "",
                            BaseBytes = msg.Args.Length > 13 ? ParseLong(msg.Arg(13)) : 0,
                            BaseFiles = msg.Args.Length > 14 ? msg.IntArg(14) : 0,
                            CreatorIdentity = msg.Args.Length > 15 ? msg.Arg(15) : "",
                            SaveSummary = msg.Args.Length > 16 ? msg.Arg(16) : "",
                            SaveIcons = msg.Args.Length > 17 ? msg.Arg(17) : "",
                            HasScreenshot = msg.Args.Length > 18 && msg.BoolArg(18),
                            CreatorName = msg.Args.Length > 19 ? msg.Arg(19) : "",
                        };
                        int existing = -1;
                        for (int i = 0; i < _rooms.Count; i++)
                        {
                            if (_rooms[i].Id == entry.Id)
                            {
                                existing = i;
                                break;
                            }
                        }
                        if (existing >= 0) _rooms[existing] = entry;
                        else _rooms.Add(entry);
                    }
                    break;

                case "WORLD_LIST_END":
                    if (_listForMyRooms && _myRoomsPage != null && _myRoomsPage.activeSelf)
                        RebuildMyRooms();
                    else
                        RebuildRoomList();
                    break;

                case "WORLD_JOIN_PENDING":
                    _hint.text = Loc.T("申请已发出，等待房主批准…", "Request sent, waiting for the host to approve…");
                    UpdateLobbyAccess(FindLobbyEntry(msg.Arg(0)), null, "pending");
                    if (_detailRoom != null && _detailRoom.Id == msg.Arg(0))
                    {
                        _detailRoom.Access = "pending";
                        _detailSaveMeta.text = Loc.T("申请已发出，等待房主处理", "Request pending");
                    }
                    break;

                case "WORLD_JOIN_ACCEPTED":
                {
                    string worldID = msg.Arg(0);
                    _hint.text = Loc.T("申请已通过，正在加入…", "Application approved; joining…");
                    UpdateLobbyAccess(FindLobbyEntry(worldID), "member", "member");
                    if (!HasActiveSession && Sender != null)
                        Sender("WORLD_JOIN", new[] { worldID });
                    break;
                }

                case "WORLD_JOIN_REJECTED":
                    _hint.text = Loc.T("房主拒绝了你的申请", "The host rejected your request");
                    UpdateLobbyAccess(FindLobbyEntry(msg.Arg(0)), null, "");
                    if (_detailRoom != null && _detailRoom.Id == msg.Arg(0))
                        _detailSaveMeta.text = Loc.T("申请被拒绝", "Request rejected");
                    break;

                case "WORLD_IMPORT_READY":
                    if (msg.Arg(0) == _pendingWorldImportID)
                        StartWorldTcpUpload(msg.Arg(1));
                    break;

                case "WORLD_IMPORT_DONE":
#if BZM_E2E
                    if (msg.Arg(0) == _lastCreatedWorldID)
                        _worldPreparedForTest = true;
#endif
                    FinishWorldImport(msg.Arg(0));
                    break;

                case "WORLD_OPENED":
                    OnWorldOpened(msg);
                    break;

                case "WORLD_COORDINATOR":
                    if (msg.Arg(0) == _worldSessionId)
                    {
                        _worldCoordinatorPid = msg.IntArg(1);
                        _roomHostId = _worldCoordinatorPid;
                        _hint.text = Loc.T("房间协调者已切换", "Room coordinator changed");
                        Plugin.Log.LogInfo("BZM: 世界协调者 → pid=" + _worldCoordinatorPid
                            + " identity=" + msg.Arg(2) + " epoch=" + msg.Arg(3));
                        Plugin.OnWorldCoordinatorChanged(msg.Arg(0), _worldCoordinatorPid);
                        RefreshRoomPage();
                    }
                    break;

                case "WORLD_DOWNLOAD_FILE":
                    if (msg.Arg(0) != _worldDownloadID) break;
                    _worldDownloadPaths.Add(msg.Arg(1));
                    _worldDownloadSizes.Add(msg.IntArg(2));
                    break;

                case "WORLD_DOWNLOAD_READY":
                    if (msg.Arg(0) == _worldDownloadID)
                        StartWorldDownload(msg.Arg(1), msg.IntArg(2), msg.IntArg(3));
                    break;

                case "WORLD_ICON":
                    OnWorldIcon(msg);
                    break;

                case "WORLD_DELETED":
                    _hint.text = Loc.T("房间已删除", "Room deleted");
                    if (_myRoomsPage != null && _myRoomsPage.activeSelf)
                        RequestRoomList(null, true);
                    else
                        RequestRoomList(null);
                    break;

                case "WORLD_LEFT":
                    _hint.text = Loc.T("已退出房间", "Left the room");
                    if (_myRoomsPage != null && _myRoomsPage.activeSelf)
                        RequestRoomList(null, true);
                    else
                        RequestRoomList(null);
                    break;

                case "WORLD_RESTORED":
                    _hint.text = Loc.T("房间已恢复", "Room restored");
                    RequestRoomList(null);
                    break;

                case "WORLD_CLOSED":
                    LeaveWorldAndReturnToMenu(
                        Loc.T("房间已保存并关闭", "Room saved and closed"));
                    break;

                case "WORLD_RESTORE_BEGIN":
                    if (msg.Arg(0) == _worldSessionId)
                    {
                        _hint.text = Loc.T("正在恢复房间变化…", "Restoring room changes…");
                        TraceRestore("begin", _restoreReason + " entities=" + msg.Arg(2));
                        Plugin.Log.LogInfo("BZM: 世界 delta 恢复开始 revision="
                            + msg.Arg(1) + " entities=" + msg.Arg(2));
                    }
                    break;

                case "WORLD_RESTORE_END":
                    if (msg.Arg(0) == _worldSessionId)
                    {
                        _worldRestoreRevision = ParseULong(msg.Arg(1));
                        _hint.text = Loc.T("房间变化已同步", "Room changes synchronized");
                        TraceRestore("completed", _restoreReason + " revision=" + _worldRestoreRevision);
                        _restoreReason = "entry";
                        // A large snapshot may take longer than the entire
                        // cooldown. The in-flight flag already covers transit.
                        _lastWorldRestoreCompletedAt = Time.realtimeSinceStartup;
                        _worldResyncInFlight = false;
#if BZM_E2E
                        _worldResyncCompletedForTest++;
#endif
                        Plugin.MarkWorldRestoreComplete(msg.Arg(0));
                        Plugin.Log.LogInfo("BZM: 世界 delta 恢复完成 revision=" + _worldRestoreRevision);
                    }
                    break;

                case "WORLD_MEMBER":
                    ApplyWorldMember(msg.Arg(0), msg.Arg(1), msg.Arg(2),
                        msg.IntArg(3) != 0, msg.Args.Length > 4 ? msg.Arg(4) : "");
                    break;

                case "WORLD_APPLICANT":
                    ApplyWorldApplicant(msg.Arg(0), msg.Arg(1));
                    break;

                case "WORLD_APPLICANT_DECIDED":
                    OnApplicantDecided(msg.Arg(1), msg.Arg(2));
                    break;

                case "WORLD_MEMBERS_END":
                    FinishWorldMembers(msg.Arg(0));
                    break;

                case "WORLD_MEMBER_UPDATED":
                    OnWorldMemberUpdated(msg.Arg(0), msg.Arg(1), msg.Arg(2));
                    break;

                case "WORLD_ERROR":
                    if (msg.Arg(0) == "open") _adoptCurrentGameWorldID = null;
                    if (msg.Arg(0) == "import") CancelNewGameUpload();
                    if (msg.Arg(0) == "restore") ClearWorldSession();
                    _hint.text = WorldErrorText(msg.Arg(1));
                    break;
            }
        }

        private void OnWorldOpened(NetMessage msg)
        {
            string worldID = msg.Arg(0);
            int hostPid = msg.IntArg(4);
            RoomEntry cached = FindLobbyEntry(worldID);
            string worldName = cached != null && !string.IsNullOrEmpty(cached.Name)
                ? cached.Name
                : (_pendingCreatedWorldName ?? worldID);
            int maxPlayers = cached != null && cached.Max > 0
                ? cached.Max
                : Math.Max(2, _pendingCreatedWorldMax);
            string joinMode = cached != null ? cached.JoinMode : _pendingCreatedWorldJoinMode;
            bool isPublic = cached != null ? cached.Public : _pendingCreatedWorldPublic;

            if (_adoptCurrentGameWorldID == worldID)
            {
                _adoptCurrentGameWorldID = null;
                EnterRoomUi(worldID, worldName, maxPlayers, joinMode, isPublic, hostPid);
                _pendingWorldRestoreID = worldID;
                Plugin.ResetWorldAnnounce();
                _hint.text = Loc.T("房间已上线", "Room is live");
                RequestRoomMembers(worldID);
                return;
            }

            _pendingJoinWorldName = worldName;
            _pendingJoinWorldMax = maxPlayers;
            _pendingJoinWorldMode = joinMode;
            _pendingJoinWorldPublic = isPublic;
            _worldDownloadID = worldID;
            _pendingWorldCoordinatorPid = hostPid;
            Plugin.ResetWorldAnnounce();
            _worldDownloadPaths.Clear();
            _worldDownloadSizes.Clear();
            _worldDownloadReceived = 0;
            _worldDownloadError = null;
            _worldDownloadRetryRequested = false;
            _worldDownloadAttempts = 0;
            _hint.text = Loc.T("正在准备房间存档…", "Preparing room save…");
            if (Sender != null) Sender("WORLD_DOWNLOAD_REQ", new[] { worldID });
        }

        private void EnterRoomUi(
            string worldID, string worldName, int maxPlayers,
            string joinMode, bool isPublic, int hostPid)
        {
            _worldSessionId = worldID;
            _worldCoordinatorPid = hostPid;
            _pendingWorldCoordinatorPid = hostPid;
            _roomId = worldID;
            _roomName = worldName;
            _roomMax = maxPlayers;
            _roomJoinMode = joinMode;
            _roomPublic = isPublic;
            _roomHostId = hostPid;
            if (MyId > 0 && PlayerNameGetter != null)
                _members[MyId] = PlayerNameGetter();
        }

        private void ClearWorldSession()
        {
            string session = _worldSessionId;
            _worldSessionId = null;
            _worldCoordinatorPid = 0;
            _pendingWorldCoordinatorPid = 0;
            _worldReadySlot = null;
            _downloadedWorldID = null;
            _worldDownloadRetryRequested = false;
            _worldDownloadAttempts = 0;
            _pendingWorldRestoreID = null;
            _restoreReason = "entry";
            _worldRestoreRevision = 0;
            _worldResyncInFlight = false;
            _lastWorldRestoreCompletedAt = -10f;
            _lastRepairFallback = float.NegativeInfinity;
            _repairWarningShown = false;
            // A finished room must not leave the previous room's save selected
            // for the next Create Room click. Require an explicit fresh choice;
            // otherwise “New Game” can silently reuse the old imported save.
            _saveSlot = "";
            _saveSlotChosen = false;
            if (!string.IsNullOrEmpty(session) && _roomId == session)
                ResetRoomState();
            Plugin.ResetWorldAnnounce();
        }

        internal void OnRepairFailed(string code)
        {
            // A missing authoritative record cannot be reconstructed by
            // repeatedly loading the same snapshot. Keep failed UIDs paused.
            if (_worldResyncInFlight || !string.IsNullOrEmpty(_pendingWorldRestoreID)) return;
            if (Time.unscaledTime - _lastRepairFallback >= 60f
                && Time.realtimeSinceStartup - _lastWorldRestoreCompletedAt >= 2f)
            {
                _lastRepairFallback = Time.unscaledTime;
                RequestWorldResync("repair_unavailable code=" + code);
                return;
            }
            TraceRestore("repair_failed", code);
            if (_repairWarningShown) return;
            _repairWarningShown = true;
            ErrorMessage.AddMessage(Loc.T("物品状态无法确认，请退出并重新加入房间。",
                "Item state could not be verified. Leave and rejoin the room."));
        }

        public void RequestWorldResync(string reason)
        {
            if (!IsInWorldSession || Sender == null) return;
            if (_worldResyncInFlight || !string.IsNullOrEmpty(_pendingWorldRestoreID)
                || Time.realtimeSinceStartup - _lastWorldRestoreCompletedAt < 2f)
            {
                TraceRestore("suppressed", reason);
#if BZM_E2E
                _worldResyncSuppressedForTest++;
#endif
                return;
            }
#if BZM_E2E
            _worldResyncRequestedForTest++;
#endif
            _restoreReason = reason;
            _restoreSequence++;
            TraceRestore("requested", reason);
            Plugin.ResetWorldAnnounce();
            _pendingWorldRestoreID = _worldSessionId;
            _worldRestoreRevision = 0;
            _hint.text = Loc.T("房间状态发生冲突，正在重新同步…",
                "Room state changed concurrently; resynchronizing…");
        }

        private void StartWorldUpload(string slot)
        {
            List<string> paths;
            List<int> sizes;
            byte[] blob;
            if (!SaveFiles.ReadSlot(slot, out paths, out sizes, out blob)
                || blob == null || blob.Length == 0)
            {
                _hint.text = Loc.T("读取存档失败，无法导入", "Could not read save for import");
                return;
            }
            try { blob = SaveFiles.Gzip(blob); } catch { }
            _worldUploadBlob = blob;
            _worldUploadNext = 0;
            _worldUploadCount = (blob.Length + SaveFiles.ChunkSize - 1) / SaveFiles.ChunkSize;
            _worldUploadStarted = false;
            string summary = "";
            string iconsCsv = "";
            string screenshot = "";
            string hostName = PlayerNameGetter != null ? PlayerNameGetter() : "";
            try { summary = SaveFiles.Friendly(slot); } catch { }
            try { iconsCsv = string.Join(",", SaveFiles.Badges(slot)); } catch { }
            try
            {
                byte[] shot = SaveFiles.LoadScreenshotBytes(slot);
                if (shot != null && shot.Length > 0 && shot.Length <= 200000)
                    screenshot = Convert.ToBase64String(shot);
            }
            catch { }
            Sender("WORLD_IMPORT_META", new[]
            {
                _pendingWorldImportID, summary, iconsCsv, screenshot, hostName,
            });
            Sender("WORLD_IMPORT_BEGIN", new[]
            {
                _pendingWorldImportID, blob.Length.ToString(), paths.Count.ToString(),
            });
            for (int i = 0; i < paths.Count; i++)
                Sender("WORLD_IMPORT_FILE", new[]
                {
                    _pendingWorldImportID, paths[i], sizes[i].ToString(),
                });
            Sender("WORLD_IMPORT_READY_REQ", new[] { _pendingWorldImportID });
        }

        private void StartNewGameWorld(string worldID)
        {
            _pendingNewGameWorldID = worldID;
            _pendingWorldImportID = worldID;
            _newGameBaseline = new HashSet<string>(SaveFiles.ListSlots());
            _newGameCandidateSlot = null;
            _newGameScanAt = 0f;
            _newGameSaveRequested = false;
            _newGameSaveAt = 0f;
            SetOpen(false);
            SaveLoader.StartNewGame();
        }

        private void TickNewGameWorldUpload()
        {
            if (string.IsNullOrEmpty(_pendingNewGameWorldID)
                || _worldUploadStarted || _newGameBaseline == null) return;
            float now = Time.unscaledTime;
            if (now < _newGameScanAt) return;
            _newGameScanAt = now + 0.5f;

            string candidate = null;
            string[] slots = SaveFiles.ListSlots();
            for (int i = 0; i < slots.Length; i++)
            {
                if (_newGameBaseline.Contains(slots[i])) continue;
                string info = Path.Combine(SaveFiles.Root, slots[i], "gameinfo.json");
                if (!File.Exists(info)) continue;
                candidate = slots[i];
                break;
            }
            if (candidate == null)
            {
                _newGameCandidateSlot = null;
                if (!_newGameSaveRequested && Player.main != null && !WaitScreen.IsWaiting)
                {
                    if (_newGameSaveAt == 0f) _newGameSaveAt = now + 2f;
                    else if (now >= _newGameSaveAt)
                    {
                        Plugin.Log.LogInfo("BZM: 新游戏已进入世界，触发首次保存");
                        if (SaveLoader.SaveCurrentGame()) _newGameSaveRequested = true;
                        else _newGameSaveAt = now + 2f;
                    }
                }
                return;
            }
            if (candidate != _newGameCandidateSlot)
            {
                _newGameCandidateSlot = candidate;
                _newGameCandidateSince = now;
                return;
            }
            if (now - _newGameCandidateSince < 1f) return;

            string slot = _newGameCandidateSlot;
            _newGameCandidateSlot = null;
            _newGameSaveRequested = false;
            _newGameSaveAt = 0f;
            _pendingWorldImportID = _pendingNewGameWorldID;
            _pendingWorldImportSlot = slot;
            StartWorldUpload(slot);
        }

        private void FinishWorldImport(string worldID)
        {
            string importedSlot = _pendingWorldImportSlot;
            bool newGame = _pendingNewGameWorldID == worldID;
            _pendingWorldImportID = null;
            _pendingWorldImportSlot = null;
            _worldUploadBlob = null;
            _worldUploadStarted = false;
            _worldUploadNext = 0;
            _adoptCurrentGameWorldID = worldID;
            _hint.text = Loc.T("基础存档已上传，正在打开房间…",
                "Base save uploaded; opening the room…");
            if (Sender != null) Sender("WORLD_OPEN", new[] { worldID });

            if (newGame)
            {
                _pendingNewGameWorldID = null;
                _newGameBaseline = null;
                return;
            }
            if (!string.IsNullOrEmpty(importedSlot))
                _worldReadySlot = importedSlot;
        }

        private void CancelNewGameUpload()
        {
            _pendingNewGameWorldID = null;
            _newGameBaseline = null;
            _newGameCandidateSlot = null;
            _pendingWorldImportID = null;
            _pendingWorldImportSlot = null;
            _worldUploadBlob = null;
            _worldUploadStarted = false;
            _worldUploadNext = 0;
        }

        private void StartWorldTcpUpload(string token)
        {
            if (_worldUploadBlob == null || _worldUploadStarted) return;
            _worldUploadStarted = true;
            byte[] blob = _worldUploadBlob;
            Thread thread = new Thread(() =>
            {
                try
                {
                    Net net = NetGetter != null ? NetGetter() : null;
                    if (net == null) return;
                    using (TcpClient tc = new TcpClient())
                    {
                        tc.Connect(net.Host, net.Port);
                        NetworkStream ns = tc.GetStream();
                        byte[] head = Encoding.UTF8.GetBytes(
                            "WORLD_UP_TCP " + token + " " + blob.Length + "\n");
                        ns.Write(head, 0, head.Length);
                        int index = 0;
                        for (int offset = 0; offset < blob.Length;
                            offset += SaveFiles.ChunkSize, index++)
                        {
                            int len = Math.Min(SaveFiles.ChunkSize, blob.Length - offset);
                            byte[] part = new byte[len];
                            Buffer.BlockCopy(blob, offset, part, 0, len);
                            byte[] line = Encoding.UTF8.GetBytes(
                                "UDATA " + index + " " + SaveFiles.B64(part) + "\n");
                            ns.Write(line, 0, line.Length);
                            _worldUploadNext = index + 1;
                        }
                        byte[] end = Encoding.UTF8.GetBytes("UDATA_END\n");
                        ns.Write(end, 0, end.Length);
                        ns.Flush();
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("BZM: World base 上传失败: " + e.Message);
                }
            });
            thread.IsBackground = true;
            thread.Name = "BZM-WorldImport";
            thread.Start();
            _hint.text = Loc.T("正在导入基础存档…", "Importing base save…");
        }

        private void TickWorldUi()
        {
#if BZM_E2E
            float elapsed = Time.realtimeSinceStartup - _sampleTime;
            if (elapsed >= 10f)
            {
                if (IsInWorldSession && _sampleTime > 0f)
                    TraceRestore("sample", "interval fps=" +
                        ((Time.frameCount - _sampleFrame) / elapsed).ToString("F1",
                            System.Globalization.CultureInfo.InvariantCulture)
                        + " completed=" + _worldResyncCompletedForTest
                        + " suppressed=" + _worldResyncSuppressedForTest);
                _sampleTime = Time.realtimeSinceStartup;
                _sampleFrame = Time.frameCount;
            }
#endif
            TickNewGameWorldUpload();
            if (_worldUploadStarted && _worldUploadBlob != null && _hint != null)
            {
                int done = Math.Min(_worldUploadBlob.Length,
                    _worldUploadNext * SaveFiles.ChunkSize);
                _hint.text = string.Format(Loc.T("正在导入房间… {0}%", "Importing room… {0}%"),
                    done * 100 / Math.Max(1, _worldUploadBlob.Length));
            }
            if (!string.IsNullOrEmpty(_worldReadySlot))
            {
                if (!string.IsNullOrEmpty(_downloadedWorldID))
                {
                    EnterRoomUi(_downloadedWorldID, _downloadedWorldName,
                        _downloadedWorldMax, _downloadedWorldMode,
                        _downloadedWorldPublic, _downloadedWorldHostPid);
                    Plugin.BeginWorldJoinSpawn(_downloadedWorldHostPid);
                    _downloadedWorldID = null;
                }
                string slot = _worldReadySlot;
                _worldReadySlot = null;
                SetOpen(false);
                SaveLoader.Load(slot);
            }
            if (!string.IsNullOrEmpty(_pendingWorldRestoreID)
                && Player.main != null && !WaitScreen.IsWaiting && Sender != null)
            {
                string restoreID = _pendingWorldRestoreID;
                _pendingWorldRestoreID = null;
                _worldResyncInFlight = true;
                if (_restoreReason == "entry") _restoreSequence++;
                TraceRestore("sent", _restoreReason);
#if BZM_E2E
                _worldResyncSentForTest++;
#endif
                Plugin.ReportWorldSpatialMetadataForRestore();
                Sender("WORLD_RESTORE_REQ", new[] { restoreID });
            }
            if (_worldDownloading && _hint != null)
            {
                int percent = Mathf.Clamp(
                    _worldDownloadReceived * 100 / Math.Max(1, _worldDownloadTotal),
                    0, 100);
                _hint.text = string.Format(
                    Loc.T("正在下载存档… {0}%", "Downloading save… {0}%"),
                    percent);
            }
            if (_worldDownloadRetryRequested && !_worldDownloading && Sender != null)
            {
                _worldDownloadRetryRequested = false;
                _worldDownloadPaths.Clear();
                _worldDownloadSizes.Clear();
                _worldDownloadReceived = 0;
                _hint.text = Loc.T("存档下载不完整，正在重试…",
                    "Save download was incomplete; retrying…");
                Sender("WORLD_DOWNLOAD_REQ", new[] { _worldDownloadID });
            }
            if (_worldDownloadError != null)
            {
                _hint.text = _worldDownloadError;
                _worldDownloadError = null;
            }
        }

        private void StartWorldDownload(string token, int total, int fileCount)
        {
            if (_worldDownloading || _worldDownloadPaths.Count != fileCount) return;
            _worldDownloading = true;
            _worldDownloadAttempts++;
            _worldDownloadTotal = Math.Max(1, total);
            _worldDownloadReceived = 0;
            string worldID = _worldDownloadID;
            string worldName = _pendingJoinWorldName ?? worldID;
            int maxPlayers = _pendingJoinWorldMax;
            string joinMode = _pendingJoinWorldMode;
            bool isPublic = _pendingJoinWorldPublic;
            string[] paths = _worldDownloadPaths.ToArray();
            int[] sizes = _worldDownloadSizes.ToArray();
            Thread thread = new Thread(() =>
            {
                try
                {
                    Net net = NetGetter != null ? NetGetter() : null;
                    if (net == null) throw new Exception("Net unavailable");
                    byte[] packed;
                    using (TcpClient tc = new TcpClient())
                    {
                        tc.Connect(net.Host, net.Port);
                        NetworkStream ns = tc.GetStream();
                        byte[] head = Encoding.UTF8.GetBytes("WORLD_DOWN_TCP " + token + "\n");
                        ns.Write(head, 0, head.Length);
                        using (StreamReader reader = new StreamReader(ns, Encoding.UTF8))
                        using (System.IO.MemoryStream compressed =
                            new System.IO.MemoryStream(total))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                NetMessage part = NetMessage.Parse(line);
                                if (part.Type == "WDATA_END") break;
                                if (part.Type != "WDATA") continue;
                                byte[] bytes = SaveFiles.UnB64(part.Arg(1));
                                compressed.Write(bytes, 0, bytes.Length);
                                _worldDownloadReceived = (int)compressed.Length;
                            }
                            packed = compressed.ToArray();
                        }
                    }
                    if (packed.Length != total)
                        throw new Exception("World save size mismatch");
                    byte[] raw = packed;
                    try { raw = SaveFiles.Gunzip(packed); } catch { }
                    string slot = SaveFiles.ProcessTempSlotName("world_" + worldID);
                    if (!SaveFiles.WriteSlot(slot, new List<string>(paths),
                        new List<int>(sizes), raw))
                        throw new Exception("Could not write world save");
                    _downloadedWorldID = worldID;
                    _downloadedWorldName = worldName;
                    _downloadedWorldMax = maxPlayers;
                    _downloadedWorldMode = joinMode;
                    _downloadedWorldPublic = isPublic;
                    _downloadedWorldHostPid = _pendingWorldCoordinatorPid;
                    _worldReadySlot = slot;
                    _pendingWorldRestoreID = worldID;
                _worldDownloadRetryRequested = false;
                }
                catch (Exception e)
                {
                    _worldDownloadError = "Room download failed: " + e.Message;
                    Plugin.Log.LogWarning("BZM: World 下载失败: " + e);
                if (_worldDownloadAttempts < 3
                    && !string.IsNullOrEmpty(_worldDownloadID))
                    _worldDownloadRetryRequested = true;
                }
                finally { _worldDownloading = false; }
            });
            thread.IsBackground = true;
            thread.Name = "BZM-WorldDownload";
            thread.Start();
        }

        private static string WorldErrorText(string code)
        {
            switch (code)
            {
                case "world_store_unavailable":
                    return Loc.T("服务器未启用持久房间存储", "Room storage is disabled on the server");
                case "identity_required":
                    return Loc.T("等待本机身份初始化", "Waiting for local identity");
                case "not_in_session":
                    return Loc.T("你当前不在这个房间里", "You are not currently in this room");
                case "not_creator":
                    return Loc.T("只有房主可以执行此操作", "Only the host can do that");
                case "transfer_required":
                    return Loc.T("请先转让房主，再退出房间", "Transfer room ownership before leaving");
                case "already_active":
                    return Loc.T("房间正在另一场会话中运行", "The room already has an active session");
                case "world_limit":
                    return Loc.T("已达到可创建房间数量上限", "Room limit reached");
                case "not_member":
                    return Loc.T("你还不是这个房间的成员，请先加入", "You are not a member of this room yet");
                case "not_ready":
                    return Loc.T("房间还没有可用的基础存档", "The room has no base save yet");
                case "room_not_ready":
                    return Loc.T("房间还在准备中，请等房主进入世界后再加入",
                        "The room is still preparing; wait until the host enters the world");
                case "not_coordinator":
                    return Loc.T("只有当前协调者可以保存并关闭房间", "Only the current coordinator can close the room");
                case "session_full":
                    return Loc.T("房间人数已满", "This room is full");
                case "already_in_session":
                    return Loc.T("请先离开当前房间", "Leave your current room first");
                case "session_conflict":
                    return Loc.T("房间正在启动，请稍后重试", "The room is starting; try again");
                case "forbidden":
                    return Loc.T("当前操作不被允许", "That action is not allowed");
                case "coordinator_active":
                    return Loc.T("当前协调者正在运行，请稍后重试", "The active coordinator must hand off first");
                case "not_found":
                    return Loc.T("没有找到这个房间", "That room was not found");
                case "invalid_policy":
                    return Loc.T("加入方式或公开设置无效", "The join mode or visibility is invalid");
                case "invalid_import":
                    return Loc.T("导入的基础存档过大或不完整", "The imported base save is too large or incomplete");
                case "size_mismatch":
                    return Loc.T("上传的房间存档大小不一致", "The uploaded room save size does not match");
                case "invalid_max_players":
                    return Loc.T("房间人数上限无效", "The room player limit is invalid");
                case "invalid_identity":
                    return Loc.T("玩家身份格式无效", "The player identity is invalid");
                case "invalid_entity_kind":
                case "invalid_entity_cells":
                case "invalid_entity_cell":
                case "invalid_entity_loaded":
                    return Loc.T("附近物体同步失败，已跳过并会自动重试", "An object sync failed and will retry automatically");
                case "invalid_state":
                    return Loc.T("当前房间状态不允许此操作", "The room state does not allow that action");
                case "item_claimed":
                    return Loc.T("物品已在其他位置，背包已同步", "Item already stored elsewhere. Inventory synchronized.");
                case "state_unavailable":
                    return Loc.T("房间状态暂时不可用，请重新打开", "Room state is temporarily unavailable; open it again");
                case "state_write_failed":
                    return Loc.T("房间状态保存失败，操作没有生效", "Saving room state failed; the action did not apply");
                case "internal_error":
                    return Loc.T("服务器内部错误，请查看服务器日志", "Server internal error; check the server log");
                default:
                    return Loc.T("房间操作失败：", "Room operation failed: ") + code;
            }
        }

        private static long ParseLong(string value)
        {
            long n;
            return long.TryParse(value, out n) ? n : 0;
        }

        private static ulong ParseULong(string value)
        {
            ulong n;
            return ulong.TryParse(value, out n) ? n : 0;
        }
    }
}
