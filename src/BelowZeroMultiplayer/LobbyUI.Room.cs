using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 大厅里的房间页：持久房间成员、申请队列、聊天与右下角提示。
    /// 旧临时房间协议只在 BZM_E2E 的回归场景中保留。
    /// </summary>
    public partial class LobbyUI
    {
        private sealed class RoomMemberRow
        {
            public string Identity;
            public string DisplayName;
            public string Role;
            public bool Online;
        }

        private string _roomId;
        private string _roomName;
        private int _roomCount;
        private int _roomMax;
        private int _roomHostId = -1;
        private string _roomJoinMode = "open";
        private bool _roomPublic = true;

        // playerId → display name, consumed by teammate vitals/spawn logic.
        private readonly Dictionary<int, string> _members = new Dictionary<int, string>();
        private readonly Dictionary<string, RoomMemberRow> _roomMembers =
            new Dictionary<string, RoomMemberRow>();
        private readonly Dictionary<string, string> _pending = new Dictionary<string, string>();
        private readonly List<string> _chatLines = new List<string>();

        private bool _infoRefreshing;
        private bool _roomPageDirty;
        private bool _returningToMenu;
#if BZM_E2E
        private bool _previewRoom;
#endif

        private const int MaxChatLines = 100;
        private const int ChatShownLines = 12;
        private static readonly Color RoomCardBg = new Color(0.035f, 0.085f, 0.12f, 0.94f);
        private static readonly Color RoomRowBg = new Color(0.055f, 0.13f, 0.18f, 0.82f);
        private static readonly Color RoomAccent = new Color(0.29f, 0.84f, 0.81f, 1f);

        private GameObject _roomPage;
        private Text _roomInfoText;
        private Text _roomIdText;
        private Text _membersLabel;
        private Transform _roomMemberRoot;
#if BZM_E2E
        private string _pendingUploadSlot;
#endif
        private Text _vitalsToggleText;
        private Text _pendingLabel;
        private Transform _pendingRoot;
        private Text _chatText;
        private InputField _chatInput;

        private GameObject _toastGo;
        private Text _toastText;
        private float _toastUntil;
        private readonly Queue<string> _toastQueue = new Queue<string>();

        public bool InRoom { get { return !string.IsNullOrEmpty(_roomId); } }
        public int RoomHostId { get { return _roomHostId; } }
        public string RoomId { get { return _roomId ?? ""; } }

#if BZM_E2E
        /// <summary>旧临时房间回归测试入口；正式玩家界面不会发送 ROOM_CREATE。</summary>
        public bool CreateRoomForTest(string roomName, string saveSlot)
        {
            if (Sender == null || !string.IsNullOrEmpty(_roomId)) return false;
            _saveSlot = saveSlot ?? "";
            _saveSlotChosen = true;
            _hint.text = Loc.T("正在创建…", "Creating…");
            Sender("ROOM_CREATE", new[]
            {
                roomName ?? "", "4", "open", "1", _saveSlot, "",
            });
            return true;
        }

        public bool JoinRoomForTest(string roomId)
        {
            if (Sender == null || string.IsNullOrEmpty(roomId)) return false;
            Sender("ROOM_JOIN", new[] { roomId });
            return true;
        }
#endif

        public string GetMemberName(int id)
        {
            string name;
            return _members.TryGetValue(id, out name) ? name : null;
        }

        public void MarkRoomPageDirty()
        {
            _roomPageDirty = true;
        }

        private void ResetRoomState()
        {
            _roomId = null;
            _roomName = null;
            _roomCount = 0;
            _roomMax = 0;
            _roomHostId = -1;
            _roomJoinMode = "open";
            _roomPublic = true;
            _members.Clear();
            _roomMembers.Clear();
            _pending.Clear();
            _chatLines.Clear();
            _infoRefreshing = false;
#if BZM_E2E
            _downloadedRoom = null;
            _previewRoom = false;
#endif
        }

        public void OnReconnected()
        {
#if BZM_E2E
            if (_previewRoom) return;
            _downloading = false;
            _uploading = false;
            _downBuf = null;
#endif
            CancelNewGameUpload();
            ClearWorldSession();
            ResetRoomState();
            _adoptCurrentGameWorldID = null;
            Plugin.ResetWorldAnnounce();
            RefreshRoomPage();
            Plugin.Log.LogInfo("BZM: 断线重连 → 清掉本地旧房间状态");
        }

        private void RefreshVitalsToggle()
        {
            if (_vitalsToggleText == null) return;
            _vitalsToggleText.text = Plugin.ShowTeammateVitals
                ? Loc.T("队友状态：开", "Teammate vitals: On")
                : Loc.T("队友状态：关", "Teammate vitals: Off");
        }

        private void SendRoomMeta()
        {
            if (Sender == null) return;
            string desc = "";
            string icon = "-";
            try
            {
                if (!string.IsNullOrEmpty(_saveSlot))
                {
                    desc = SaveFiles.Friendly(_saveSlot);
                    byte[] jpg = SaveFiles.LoadScreenshotBytes(_saveSlot);
                    if (jpg != null && jpg.Length > 0 && jpg.Length < 200000)
                        icon = Convert.ToBase64String(jpg);
                }
            }
            catch { }
            Sender("ROOM_META", new[] { desc, icon });
        }

        private void BuildRoomPage()
        {
            _roomPage = new GameObject("RoomPage");
            _roomPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _roomPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            Image infoCard = MakeBox(_roomPage.transform, new Vector2(-245f, -15f),
                new Vector2(470f, 450f), RoomCardBg);
            AddOutline(infoCard.transform);
            Image chatCard = MakeBox(_roomPage.transform, new Vector2(245f, -15f),
                new Vector2(450f, 450f), RoomCardBg);
            AddOutline(chatCard.transform);

            MakeBox(_roomPage.transform, new Vector2(-458f, 202f),
                new Vector2(5f, 30f), RoomAccent);
            _roomInfoText = MakeText(_roomPage.transform, "", 24, TextAnchor.MiddleLeft,
                new Vector2(-220f, 202f), new Vector2(430f, 36f));
            _roomInfoText.color = UiStyle.Text;
            _roomIdText = MakeText(_roomPage.transform, "", 17, TextAnchor.MiddleLeft,
                new Vector2(-220f, 162f), new Vector2(430f, 28f));
            _roomIdText.color = RoomAccent;
            MakeLine(_roomPage.transform, new Vector2(-245f, 136f),
                new Vector2(430f, 1f), UiStyle.Border);

            _membersLabel = MakeText(_roomPage.transform, "", 16, TextAnchor.MiddleLeft,
                new Vector2(-220f, 117f), new Vector2(430f, 24f));
            _membersLabel.color = UiStyle.TextDim;

            GameObject memberRoot = new GameObject("MemberList");
            memberRoot.transform.SetParent(_roomPage.transform, false);
            RectTransform mrt = memberRoot.AddComponent<RectTransform>();
            mrt.anchorMin = mrt.anchorMax = new Vector2(0.5f, 0.5f);
            mrt.pivot = new Vector2(0.5f, 0.5f);
            mrt.anchoredPosition = new Vector2(-245f, 38f);
            mrt.sizeDelta = new Vector2(430f, 124f);
            VerticalLayoutGroup ml = memberRoot.AddComponent<VerticalLayoutGroup>();
            ml.childControlWidth = true;
            ml.childControlHeight = true;
            ml.childForceExpandHeight = false;
            ml.childForceExpandWidth = true;
            ml.spacing = 3f;
            _roomMemberRoot = memberRoot.transform;

            MakeLine(_roomPage.transform, new Vector2(-245f, -31f),
                new Vector2(430f, 1f), UiStyle.Border);
            _pendingLabel = MakeText(_roomPage.transform, "", 16, TextAnchor.MiddleLeft,
                new Vector2(-220f, -53f), new Vector2(430f, 26f));
            _pendingLabel.color = UiStyle.Warn;

            GameObject pendingRoot = new GameObject("PendingList");
            pendingRoot.transform.SetParent(_roomPage.transform, false);
            RectTransform prt = pendingRoot.AddComponent<RectTransform>();
            prt.anchorMin = prt.anchorMax = new Vector2(0.5f, 0.5f);
            prt.pivot = new Vector2(0.5f, 0.5f);
            prt.anchoredPosition = new Vector2(-245f, -120f);
            prt.sizeDelta = new Vector2(430f, 110f);
            _pendingRoot = pendingRoot.transform;

            MakeButton(_roomPage.transform, Loc.T("离开房间", "Leave room"),
                new Vector2(-380f, -270f), new Vector2(160f, 44f), LeaveCurrentRoom);

            Button vb = MakeButton(_roomPage.transform, "", new Vector2(180f, -270f),
                new Vector2(210f, 44f), () =>
                {
                    Plugin.ToggleTeammateVitals();
                    RefreshVitalsToggle();
                });
            _vitalsToggleText = vb.GetComponentInChildren<Text>(true);
            RefreshVitalsToggle();

            MakeBox(_roomPage.transform, new Vector2(36f, 202f),
                new Vector2(5f, 30f), RoomAccent);
            Text chatTitle = MakeText(_roomPage.transform, Loc.T("聊天", "Chat"), 24,
                TextAnchor.MiddleLeft, new Vector2(245f, 202f), new Vector2(406f, 36f));
            chatTitle.color = UiStyle.Text;
            MakeLine(_roomPage.transform, new Vector2(245f, 174f),
                new Vector2(406f, 1f), UiStyle.Border);
            _chatText = MakeText(_roomPage.transform, "", 18, TextAnchor.UpperLeft,
                new Vector2(245f, 15f), new Vector2(406f, 235f));
            _chatText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _chatText.verticalOverflow = VerticalWrapMode.Truncate;
            _chatText.lineSpacing = 1.15f;
            _chatInput = MakeInput(_roomPage.transform, Loc.T("说点什么…", "Say something…"),
                new Vector2(190f, -180f), new Vector2(280f, 42f));
            MakeButton(_roomPage.transform, Loc.T("发送", "Send"),
                new Vector2(365f, -180f), new Vector2(90f, 42f), SendChat, BtnKind.Primary);
        }

        private void BuildToast()
        {
            _toastGo = new GameObject("Toast");
            _toastGo.transform.SetParent(transform, false);
            RectTransform rt = _toastGo.AddComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(1f, 0f);
            rt.pivot = new Vector2(1f, 0f);
            rt.anchoredPosition = new Vector2(-40f, 40f);
            rt.sizeDelta = new Vector2(460f, 56f);

            Image bg = _toastGo.AddComponent<Image>();
            bg.sprite = UiStyle.Rounded;
            bg.type = Image.Type.Sliced;
            bg.color = UiStyle.PanelBg;
            AddOutline(_toastGo.transform);

            _toastText = MakeText(_toastGo.transform, "", 18, TextAnchor.MiddleLeft,
                Vector2.zero, new Vector2(440f, 52f));
            _toastText.color = UiStyle.Accent;
            RectTransform trt = _toastText.GetComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(12f, 0f);
            trt.offsetMax = new Vector2(-12f, 0f);
            _toastGo.SetActive(false);
        }

        private void OnRoomMessage(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "ROOM_LEFT":
                {
                    int pid = msg.IntArg(0);
                    string name = msg.Arg(1);
                    _members.Remove(pid);
                    Toast(name + Loc.T(" 离开房间", " left the room"));
                    if (IsInWorldSession) RequestRoomMembers(_roomId);
                    else RefreshRoomPage();
                    break;
                }

                case "ROOM_DISSOLVED":
                    LeaveWorldAndReturnToMenu(
                        Loc.T("房间已关闭: ", "Room closed: ") + Loc.Server(msg.Arg(0)));
                    break;

                case "CHAT":
                {
                    string line = msg.Arg(1) + ": " + msg.Arg(2);
                    _chatLines.Add(line);
                    if (_chatLines.Count > MaxChatLines) _chatLines.RemoveAt(0);
                    RefreshChat();
                    if (!_isOpen || _roomPage == null || !_roomPage.activeSelf) Toast(line);
                    break;
                }

#if BZM_E2E
                case "ROOM_CREATED":
                    Plugin.ResetWorldAnnounce();
                    _roomId = msg.Arg(0);
                    _roomName = "";
                    _roomHostId = MyId;
                    _hint.text = Loc.T("房间已创建 · 房间 ID：「", "Room created · Room ID: “") + _roomId
                        + Loc.T("」—— 把这个 ID 告诉朋友", "” — share this ID with your friend");
                    SendRoomMeta();
                    RequestRoomInfo();
                    SetOpen(false);
                    if (!string.IsNullOrEmpty(_saveSlot))
                    {
                        _pendingUploadSlot = _saveSlot;
                        SaveLoader.Load(_saveSlot);
                    }
                    else
                    {
                        SaveLoader.StartNewGame();
                    }
                    break;

                case "ROOM_JOINED":
                    Plugin.ResetWorldAnnounce();
                    _roomId = msg.Arg(0);
                    _roomHostId = msg.IntArg(2);
                    _roomCount = msg.IntArg(4);
                    _roomMax = msg.IntArg(5);
                    _members.Clear();
                    RequestRoomInfo();
                    break;

                case "ROOM_PENDING":
                    _hint.text = Loc.T("申请已发出，等房主批准…", "Request sent, waiting for the host to approve…");
                    break;

                case "ROOM_INFO_LINE":
                    _members.Clear();
                    _pending.Clear();
                    _infoRefreshing = true;
                    if (msg.Args.Length >= 8)
                    {
                        _roomId = msg.Arg(0);
                        _roomName = msg.Arg(1);
                        _roomCount = msg.IntArg(2);
                        _roomMax = msg.IntArg(3);
                        _roomJoinMode = msg.Arg(4);
                        _roomPublic = msg.BoolArg(5);
                        _roomHostId = msg.IntArg(7);
                    }
                    break;

                case "ROOM_INFO_END":
                    _infoRefreshing = false;
                    RefreshRoomPage();
                    break;

                case "ROOM_MEMBER":
                {
                    int pid = msg.IntArg(0);
                    if (pid > 0)
                    {
                        _members[pid] = msg.Arg(1);
                        RefreshRoomPage();
                    }
                    break;
                }

                case "ROOM_APPLY":
                {
                    int pid = msg.IntArg(0);
                    if (pid > 0)
                    {
                        _pending[pid.ToString()] = msg.Arg(1);
                        if (!_infoRefreshing) Toast(msg.Arg(1) + Loc.T(" 申请加入房间", " requested to join"));
                        RefreshRoomPage();
                    }
                    break;
                }

                case "SAVE_READY":
                    if (MyId != _roomHostId && _downloadedRoom != _roomId) StartDownload();
                    break;
                case "SAVE_INFO":
                    OnSaveInfo(msg);
                    break;
                case "SAVE_FILE":
                    OnSaveFileLine(msg);
                    break;
                case "SAVE_CHUNK":
                    OnSaveChunk(msg);
                    break;
#endif
            }
        }

        private int MyId
        {
            get { return MyIdGetter != null ? MyIdGetter() : 0; }
        }

        private void RequestRoomInfo()
        {
            if (Sender != null) Sender("ROOM_INFO", new string[0]);
        }

        private void RequestRoomMembers(string worldID)
        {
            if (string.IsNullOrEmpty(worldID) || Sender == null) return;
            if (worldID == _roomId)
            {
                _roomMembers.Clear();
                _pending.Clear();
                RefreshRoomPage();
            }
            Sender("WORLD_MEMBERS_REQ", new[] { worldID });
        }

        private void ApplyWorldMember(
            string worldID, string id, string role, bool online, string displayName = null)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (worldID == _roomId)
            {
                _roomMembers[id] = new RoomMemberRow
                {
                    Identity = id,
                    DisplayName = displayName ?? "",
                    Role = role == "creator" ? "creator" : "member",
                    Online = online,
                };
                _pending.Remove(id);
                _roomCount = _roomMembers.Count;
                _roomPageDirty = true;
            }
            if (_detailRoom != null && _detailRoom.Id == worldID && _detailPage != null
                && _detailPage.activeSelf)
            {
                if (role == "creator" && !string.IsNullOrEmpty(displayName))
                {
                    _detailRoom.CreatorName = displayName;
                    _detailSub.text = Loc.T("房主 ", "Host ") + displayName
                        + "   ·   " + Loc.T("房间 ID ", "Room ID ") + _detailRoom.Id;
                }
                _detailMemberEntries.Add(new DetailMemberEntry
                {
                    Name = !string.IsNullOrEmpty(displayName)
                        ? displayName : FriendlyIdentity(id),
                    Role = role == "creator" ? "creator" : "member",
                    Online = online,
                });
                RebuildDetailMemberRows();
            }
            if (_transferPage != null && _transferPage.activeSelf)
                AddTransferCandidate(worldID, id, role, online, displayName);
        }

        private void ApplyWorldApplicant(string worldID, string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (worldID == _roomId && IsInWorldSession)
            {
                _pending[id] = FriendlyIdentity(id);
                if (!_infoRefreshing)
                    Toast(FriendlyIdentity(id) + Loc.T(" 申请加入房间", " requested to join"));
                _roomPageDirty = true;
            }
        }

        private void FinishWorldMembers(string worldID)
        {
            if (worldID == _roomId)
            {
                _infoRefreshing = false;
                _roomCount = _roomMembers.Count;
                RefreshRoomPage();
            }
            if (_detailRoom != null && _detailRoom.Id == worldID
                && _detailPage != null && _detailPage.activeSelf)
            {
                RebuildDetailMemberRows();
            }
            if (_transferPage != null && _transferPage.activeSelf)
                FinishTransferMembers(worldID);
        }

        private void OnApplicantDecided(string id, string decision)
        {
            _pending.Remove(id);
            _roomPageDirty = true;
            if (decision == "accepted")
                _hint.text = Loc.T("已批准申请", "Application approved");
            else
                _hint.text = Loc.T("已拒绝申请", "Application rejected");
        }

        private void OnWorldMemberUpdated(string worldID, string id, string role)
        {
            for (int i = 0; i < _rooms.Count; i++)
            {
                if (_rooms[i].Id == worldID && id == Plugin.CurrentPlayerIdentity)
                {
                    _rooms[i].Role = role == "kicked" ? "" : role;
                    if (role == "kicked") _rooms[i].Access = "";
                }
            }
            if (role == "kicked" && id == Plugin.CurrentPlayerIdentity)
            {
                LeaveWorldAndReturnToMenu(
                    Loc.T("你已被房主移出房间", "The host removed you from the room"));
                return;
            }
            if (id == Plugin.CurrentPlayerIdentity && _transferPage != null
                && _transferPage.activeSelf)
            {
                _hint.text = Loc.T("已转让房主", "Host transferred");
                ShowPage(_myRoomsPage);
                RequestRoomList(null, true);
                return;
            }
            if (id == Plugin.CurrentPlayerIdentity && _myRoomsPage != null
                && _myRoomsPage.activeSelf)
            {
                RequestRoomList(null, true);
            }
            if (worldID == _roomId)
            {
                _pending.Remove(id);
                RequestRoomMembers(worldID);
            }
        }

        private void LeaveCurrentRoom()
        {
            if (!InRoom) return;
            if (Sender != null) Sender("ROOM_LEAVE", new string[0]);
            LeaveWorldAndReturnToMenu(Loc.T("已离开房间", "Left the room"));
        }

        private void LeaveWorldAndReturnToMenu(string message)
        {
            ClearWorldSession();
            ResetRoomState();
            _hint.text = message;
            if (Player.main != null && !_returningToMenu)
            {
                _returningToMenu = true;
                if (SaveLoader.QuitToMainMenu())
                {
                    if (_isOpen) SetOpen(false);
                    return;
                }
                _returningToMenu = false;
                _hint.text = Loc.T("返回主菜单失败，请手动退出当前存档",
                    "Could not return to the main menu; exit the save manually");
            }
            if (_isOpen)
            {
                ShowPage(_lobbyPage);
                RequestRoomList(null);
            }
        }

        private void SendChat()
        {
            if (_chatInput == null || Sender == null) return;
            string text = _chatInput.text.Trim();
            if (text.Length == 0) return;
            Sender("CHAT", new[] { text });
            _chatInput.text = "";
        }

        private void Approve(string key)
        {
            if (Sender == null) return;
            RemovePending(key);
            if (IsInWorldSession)
            {
                Sender("WORLD_MEMBER_APPROVE", new[] { _roomId, key });
                return;
            }
            int pid;
            if (int.TryParse(key, out pid)) Sender("ROOM_APPROVE", new[] { pid.ToString() });
        }

        private void Reject(string key)
        {
            if (Sender == null) return;
            RemovePending(key);
            if (IsInWorldSession)
            {
                Sender("WORLD_MEMBER_REJECT", new[] { _roomId, key });
                return;
            }
            int pid;
            if (int.TryParse(key, out pid)) Sender("ROOM_REJECT", new[] { pid.ToString() });
        }

        private void RemovePending(string key)
        {
            if (_pending.Remove(key)) _roomPageDirty = true;
        }

        private void KickWorldMember(string identity)
        {
            if (Sender == null || !IsInWorldSession || string.IsNullOrEmpty(identity)) return;
            Sender("WORLD_MEMBER_KICK", new[] { _roomId, identity });
        }

        private void RefreshRoomPage()
        {
            if (_roomPage == null) return;
            if (!InRoom)
            {
                _roomInfoText.text = Loc.T("（不在房间里）", "(not in a room)");
                if (_roomIdText != null) _roomIdText.text = "";
                if (_membersLabel != null) _membersLabel.text = "";
                if (_pendingLabel != null) _pendingLabel.text = "";
                ClearChildren(_roomMemberRoot);
                ClearChildren(_pendingRoot);
                return;
            }

            string name = string.IsNullOrEmpty(_roomName) ? _roomId : _roomName;
            _roomInfoText.text = string.Format(Loc.T("{0}   ·   {1}/{2} 人", "{0}   ·   {1}/{2} players"),
                name, _roomCount, _roomMax);
            if (_roomIdText != null)
                _roomIdText.text = Loc.T("房间 ID：", "Room ID: ") + _roomId;
            _title.text = Loc.T("房间", "Room");

            if (IsInWorldSession
#if BZM_E2E
                || _previewRoom
#endif
            )
            {
                if (_membersLabel != null)
                    _membersLabel.text = Loc.T("成员 ", "Members ") + _roomMembers.Count + " / " + _roomMax;
                RebuildWorldMemberRows();
            }
#if BZM_E2E
            else
            {
                if (_membersLabel != null)
                    _membersLabel.text = Loc.T("成员 ", "Members ") + _members.Count + " / " + _roomMax;
                RebuildLegacyMemberRows();
            }
#endif

            if (_pending.Count == 0) _pendingLabel.text = "";
            else _pendingLabel.text = Loc.T("有人申请加入：", "Join requests: ") + _pending.Count;
            RebuildPending();
        }

        private void RebuildWorldMemberRows()
        {
            ClearChildren(_roomMemberRoot);
            if (_roomMembers.Count == 0)
            {
                MakeText(_roomMemberRoot, Loc.T("正在读取成员…", "Loading members…"),
                    16, TextAnchor.MiddleLeft, Vector2.zero, new Vector2(460f, 28f));
                return;
            }
            List<RoomMemberRow> rows = new List<RoomMemberRow>(_roomMembers.Values);
            rows.Sort((a, b) =>
            {
                if (a.Role == "creator" && b.Role != "creator") return -1;
                if (b.Role == "creator" && a.Role != "creator") return 1;
                return string.CompareOrdinal(a.Identity, b.Identity);
            });
            string self = Plugin.CurrentPlayerIdentity;
            string selfName = PlayerNameGetter != null ? PlayerNameGetter() : "";
            bool canManage = false;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Identity == self && rows[i].Role == "creator") canManage = true;

            for (int i = 0; i < rows.Count; i++)
            {
                RoomMemberRow row = rows[i];
                string label = !string.IsNullOrEmpty(row.DisplayName)
                    ? row.DisplayName
                    : row.Identity == self && !string.IsNullOrEmpty(selfName)
                        ? selfName
                        : FriendlyIdentity(row.Identity);
                string marker = row.Role == "creator"
                    ? "<color=#4AD6CE>★</color>" : "<color=#83AAAD>●</color>";
                string presence = row.Online
                    ? "<color=#64D79D>在线</color>" : "<color=#83AAAD>离线</color>";
                label = marker + "   " + label + "   " + presence;
                if (row.Role == "creator") label += Loc.T("  [房主]", "  [Host]");
                if (row.Identity == self) label += Loc.T("  (我)", "  (you)");

                GameObject line = new GameObject("MemberRow");
                line.transform.SetParent(_roomMemberRoot, false);
                Image rowBg = line.AddComponent<Image>();
                rowBg.sprite = UiStyle.Rounded;
                rowBg.type = Image.Type.Sliced;
                rowBg.color = RoomRowBg;
                rowBg.raycastTarget = false;
                HorizontalLayoutGroup h = line.AddComponent<HorizontalLayoutGroup>();
                h.childControlWidth = true;
                h.childControlHeight = true;
                h.childForceExpandWidth = false;
                h.childForceExpandHeight = true;
                h.spacing = 6f;
                LayoutElement le = line.AddComponent<LayoutElement>();
                le.preferredHeight = 28f;
                le.minHeight = 28f;

                Text text = MakeText(line.transform, label, 16, TextAnchor.MiddleLeft,
                    Vector2.zero, new Vector2(340f, 28f));
                LayoutElement tl = text.gameObject.AddComponent<LayoutElement>();
                tl.preferredWidth = 340f;
                tl.preferredHeight = 28f;
                text.supportRichText = true;

                if (canManage && row.Role != "creator" && row.Identity != self)
                {
                    string identity = row.Identity;
                    Button kick = MakeButton(line.transform, Loc.T("踢出", "Remove"),
                        Vector2.zero, new Vector2(78f, 26f), () => KickWorldMember(identity),
                        BtnKind.Danger);
                    LayoutElement kl = kick.gameObject.AddComponent<LayoutElement>();
                    kl.preferredWidth = 78f;
                    kl.preferredHeight = 26f;
                }
            }
        }

#if BZM_E2E
        public bool OpenRoomPageForPreview()
        {
            if (_panel == null) return false;
            _previewRoom = true;
            string self = Plugin.CurrentPlayerIdentity;
            if (string.IsNullOrEmpty(self))
                self = "anon:0000000000000000000000000000beef";
            _roomId = "world_preview1234";
            _roomName = Loc.T("旧大厅联机预览", "Lobby room preview");
            _roomMax = 4;
            _roomHostId = MyId;
            _roomJoinMode = "apply";
            _roomPublic = true;
            _roomMembers.Clear();
            _roomMembers[self] = new RoomMemberRow
            {
                Identity = self, Role = "creator", Online = true,
            };
            _roomMembers["anon:00000000000000000000000000000002"] =
                new RoomMemberRow
                {
                    Identity = "anon:00000000000000000000000000000002",
                    Role = "member",
                    Online = true,
                };
            _pending.Clear();
            _pending["anon:00000000000000000000000000000003"] =
                FriendlyIdentity("anon:00000000000000000000000000000003");
            _roomCount = _roomMembers.Count;
            SetOpen(true);
            RefreshRoomPage();
            return true;
        }

        private void RebuildLegacyMemberRows()
        {
            ClearChildren(_roomMemberRoot);
            foreach (KeyValuePair<int, string> kv in _members)
            {
                string label = kv.Value;
                if (kv.Key == _roomHostId) label += Loc.T("  [房主]", "  [Host]");
                if (kv.Key == MyId) label += Loc.T("  (我)", "  (you)");
                MakeText(_roomMemberRoot, label, 17, TextAnchor.MiddleLeft,
                    Vector2.zero, new Vector2(460f, 25f));
            }
        }
#endif

        private void RebuildPending()
        {
            ClearChildren(_pendingRoot);
            int index = 0;
            foreach (KeyValuePair<string, string> kv in _pending)
            {
                string key = kv.Key;
                string name = kv.Value;
                GameObject row = new GameObject("PendingRow", typeof(RectTransform));
                row.transform.SetParent(_pendingRoot, false);
                RectTransform rowRect = row.GetComponent<RectTransform>();
                rowRect.anchorMin = rowRect.anchorMax = new Vector2(0f, 1f);
                rowRect.pivot = new Vector2(0f, 1f);
                rowRect.anchoredPosition = new Vector2(0f, -index * 36f);
                rowRect.sizeDelta = new Vector2(430f, 32f);
                Image rowBg = row.AddComponent<Image>();
                rowBg.sprite = UiStyle.Rounded;
                rowBg.type = Image.Type.Sliced;
                rowBg.color = RoomRowBg;
                rowBg.raycastTarget = false;

                Text t = MakeText(row.transform, name, 17, TextAnchor.MiddleLeft,
                    new Vector2(-80f, 0f), new Vector2(270f, 32f));

                Button ok = MakeButton(row.transform, Loc.T("批准", "Approve"),
                    new Vector2(95f, 0f), new Vector2(78f, 30f), () => Approve(key), BtnKind.Primary);

                Button no = MakeButton(row.transform, Loc.T("拒绝", "Reject"),
                    new Vector2(177f, 0f), new Vector2(78f, 30f), () => Reject(key));
                index++;
            }
        }

        private static void ClearChildren(Transform root)
        {
            if (root == null) return;
            for (int i = root.childCount - 1; i >= 0; i--)
                DestroyImmediate(root.GetChild(i).gameObject);
        }

        private string FriendlyIdentity(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.StartsWith("steam:")) return "Steam · " + value.Substring(value.Length - 6);
            if (value.StartsWith("anon:")) return Loc.T("匿名玩家 · ", "Anonymous · ")
                + value.Substring(value.Length - 6).ToUpperInvariant();
            return value.Length > 24
                ? value.Substring(0, 10) + "…" + value.Substring(value.Length - 8)
                : value;
        }

        private void RefreshChat()
        {
            if (_chatText == null) return;
            int start = Mathf.Max(0, _chatLines.Count - ChatShownLines);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = start; i < _chatLines.Count; i++) sb.Append(_chatLines[i]).Append('\n');
            _chatText.text = sb.ToString();
        }

#if BZM_E2E
        private long _hostSlotFingerprint;
        private float _hostSlotTimer;

        // Legacy temporary-room E2E only. Persistent worlds never re-upload a
        // whole local save; their authoritative changes travel as deltas.
        private void WatchHostSlot()
        {
            if (IsInWorldSession || string.IsNullOrEmpty(_roomId) || MyId != _roomHostId) return;
            if (SaveLoadManager.main == null) return;
            _hostSlotTimer += Time.unscaledDeltaTime;
            if (_hostSlotTimer < 2f) return;
            _hostSlotTimer = 0f;
            string slot = SaveLoadManager.main.GetCurrentSlot();
            if (string.IsNullOrEmpty(slot)) return;
            long fp = SaveFiles.Fingerprint(slot);
            if (fp == 0) return;
            if (_hostSlotFingerprint == 0) { _hostSlotFingerprint = fp; return; }
            if (fp == _hostSlotFingerprint) return;
            _hostSlotFingerprint = fp;
            StartUpload(slot);
        }
#endif

        private void Toast(string message)
        {
            if (!string.IsNullOrEmpty(message)) _toastQueue.Enqueue(message);
        }

        private void UpdateToast()
        {
            if (_toastGo == null) return;
            float now = Time.unscaledTime;
            if (_toastGo.activeSelf && now < _toastUntil) return;
            if (_toastQueue.Count == 0)
            {
                if (_toastGo.activeSelf && now >= _toastUntil) _toastGo.SetActive(false);
                return;
            }
            _toastText.text = _toastQueue.Dequeue();
            _toastGo.SetActive(true);
            _toastUntil = now + 3.5f;
        }
    }
}
