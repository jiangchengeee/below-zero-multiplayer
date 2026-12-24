using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 游戏内那个"房间页"：房间信息、成员、申请队列、聊天、右下角提示。
    /// 和 LobbyUI 是同一个 MonoBehaviour（partial class），只是拆文件免得太长。
    /// </summary>
    public partial class LobbyUI
    {
        // ---- 房间状态（跟着服务器发来的消息更新）----
        private string _roomId;
        private string _roomName;
        private int _roomCount;
        private int _roomMax;
        private int _roomHostId = -1;
        private string _roomJoinMode = "open";
        private bool _roomPublic = true;

        private readonly Dictionary<int, string> _members = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _pending = new Dictionary<int, string>();
        private readonly List<string> _chatLines = new List<string>();

        private bool _infoRefreshing;
        private bool _roomPageDirty;

        private const int MaxChatLines = 100;
        private const int ChatShownLines = 12;

        // ---- 房间页控件 ----
        private GameObject _roomPage;
        private Text _roomInfoText;
        private Text _roomIdText;
        private string _pendingUploadSlot;
        private Button _saveLocalBtn;
        private Button _dissolveBtn;
        private Text _vitalsToggleText;
        private Text _roomMembersText;
        private Text _pendingLabel;
        private Transform _pendingRoot;
        private Text _chatText;
        private InputField _chatInput;

        // ---- 右下角提示 ----
        private GameObject _toastGo;
        private Text _toastText;
        private float _toastUntil;
        private readonly Queue<string> _toastQueue = new Queue<string>();

        /// <summary>在不在房间里。</summary>
        public bool InRoom { get { return !string.IsNullOrEmpty(_roomId); } }

        /// <summary>房主的 playerId（出生逻辑要往房主那儿传送）。</summary>
        public int RoomHostId { get { return _roomHostId; } }

        public string RoomId { get { return _roomId ?? ""; } }

        /// <summary>自动化测试入口：走与界面按钮完全相同的协议路径。</summary>
        public bool CreateRoomForTest(string roomName, string saveSlot)
        {
            if (Sender == null || !string.IsNullOrEmpty(_roomId)) return false;
            _saveSlot = saveSlot ?? "";
            _saveSlotChosen = true;
            _hint.text = Loc.T("正在创建…", "Creating…");
            Sender("ROOM_CREATE", new[]
            {
                roomName ?? "",
                "4",
                "open",
                "1",
                _saveSlot,
                "",
            });
            return true;
        }

        public bool JoinRoomForTest(string roomId)
        {
            if (Sender == null || string.IsNullOrEmpty(roomId)) return false;
            Sender("ROOM_JOIN", new[] { roomId });
            return true;
        }

        /// <summary>房间成员的名字（队伍状态面板用）。</summary>
        public string GetMemberName(int id)
        {
            string n;
            return _members.TryGetValue(id, out n) ? n : null;
        }

        /// <summary>服务器来了新的玩家状态（血量等）→ 下一帧刷新房间页。</summary>
        public void MarkRoomPageDirty()
        {
            _roomPageDirty = true;
        }

        /// <summary>
        /// 断线重连之后：服务器已经把我们当新人（新 playerId、不在任何房间）。
        /// 清掉本地残留的房间状态，否则 Ctrl+R 会打开一个服务器上早就没了的旧房间页，
        /// 点“离开房间”服务器也没反应（它本来就不认为你在房间里）→ 卡住。
        /// </summary>
        public void OnReconnected()
        {
            _downloading = false;
            _uploading = false;
            _downBuf = null;
            _roomId = null;
            _roomName = null;
            _roomCount = 0;
            _roomMax = 0;
            _roomHostId = -1;
            _members.Clear();
            _pending.Clear();
            _chatLines.Clear();
            _downloadedRoom = null;
            CancelNewGameUpload();
            _adoptCurrentGameWorldID = null;
            ClearWorldSession();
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

        /// <summary>房主：把存档的描述（"生存 · 6 小时 · 日期"）+ screenshot.jpg 发给服务器（房间详情页用）。</summary>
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
                    {
                        icon = Convert.ToBase64String(jpg);
                    }
                }
            }
            catch { }
            Sender("ROOM_META", new[] { desc, icon });
        }

        // ================= 造界面 =================

        private void BuildRoomPage()
        {
            _roomPage = new GameObject("RoomPage");
            _roomPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _roomPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            // ---- 左边：房间信息 ----
            _roomInfoText = MakeText(_roomPage.transform, "", 22, TextAnchor.MiddleLeft,
                new Vector2(-250f, 202f), new Vector2(460f, 36f));

            // 房间 ID 单独一行、大号亮青 —— 房主要念给朋友听，得一眼看得到
            _roomIdText = MakeText(_roomPage.transform, "", 24, TextAnchor.MiddleLeft,
                new Vector2(-250f, 163f), new Vector2(460f, 34f));
            _roomIdText.color = UiStyle.Accent;

            _roomMembersText = MakeText(_roomPage.transform, "", 20, TextAnchor.UpperLeft,
                new Vector2(-250f, 80f), new Vector2(460f, 116f));
            _roomMembersText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _roomMembersText.verticalOverflow = VerticalWrapMode.Overflow;

            _pendingLabel = MakeText(_roomPage.transform, "", 20, TextAnchor.MiddleLeft,
                new Vector2(-250f, -5f), new Vector2(460f, 28f));
            _pendingLabel.color = UiStyle.Warn;

            // 申请队列容器（每行：名字 + 批准 + 拒绝）
            GameObject pendingRoot = new GameObject("PendingList");
            pendingRoot.transform.SetParent(_roomPage.transform, false);
            RectTransform prt = pendingRoot.AddComponent<RectTransform>();
            prt.anchorMin = new Vector2(0.5f, 0.5f);
            prt.anchorMax = new Vector2(0.5f, 0.5f);
            prt.pivot = new Vector2(0.5f, 0.5f);
            prt.anchoredPosition = new Vector2(-250f, -70f);
            prt.sizeDelta = new Vector2(460f, 120f);

            VerticalLayoutGroup vlg = pendingRoot.AddComponent<VerticalLayoutGroup>();
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.spacing = 6f;

            _pendingRoot = pendingRoot.transform;

            MakeButton(_roomPage.transform, Loc.T("离开房间", "Leave room"), new Vector2(-380f, -270f), new Vector2(160f, 44f),
                () => { if (Sender != null) Sender("ROOM_LEAVE", new string[0]); });

            _dissolveBtn = MakeButton(_roomPage.transform, Loc.T("解散房间", "Dissolve room"), new Vector2(-200f, -270f), new Vector2(160f, 44f),
                () => { if (Sender != null) Sender("ROOM_DISSOLVE", new string[0]); }, BtnKind.Danger);

            // 只有"加入别人房间"的人才有这份临时存档，才需要这个按钮
            _saveLocalBtn = MakeButton(_roomPage.transform, Loc.T("保存到本地", "Save locally"), new Vector2(-20f, -270f),
                new Vector2(170f, 44f), DoSaveLocal);
            _saveLocalBtn.gameObject.SetActive(false);

            // 队友头顶状态显示 开关（Ctrl+R 房间页里）
            Button vb = MakeButton(_roomPage.transform, "", new Vector2(180f, -270f), new Vector2(210f, 44f),
                () => { Plugin.ToggleTeammateVitals(); RefreshVitalsToggle(); });
            _vitalsToggleText = vb.GetComponentInChildren<Text>(true);
            RefreshVitalsToggle();

            // ---- 右边：聊天 ----
            Text chatTitle = MakeText(_roomPage.transform, Loc.T("聊天", "Chat"), 22, TextAnchor.MiddleLeft,
                new Vector2(250f, 200f), new Vector2(400f, 40f));
            chatTitle.color = UiStyle.Accent;

            _chatText = MakeText(_roomPage.transform, "", 18, TextAnchor.LowerLeft,
                new Vector2(250f, 100f), new Vector2(420f, 170f));
            _chatText.horizontalOverflow = HorizontalWrapMode.Wrap;
            _chatText.verticalOverflow = VerticalWrapMode.Truncate;

            _chatInput = MakeInput(_roomPage.transform, Loc.T("说点什么…", "Say something…"),
                new Vector2(200f, -20f), new Vector2(300f, 44f));

            MakeButton(_roomPage.transform, Loc.T("发送", "Send"), new Vector2(420f, -20f), new Vector2(90f, 44f),
                SendChat, BtnKind.Primary);
        }

        private void BuildToast()
        {
            // 右下角的提示：单独挂在 Canvas 下面，不在弹窗里 —— 弹窗关着也要能看见
            _toastGo = new GameObject("Toast");
            _toastGo.transform.SetParent(transform, false);

            RectTransform rt = _toastGo.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(1f, 0f);
            rt.anchorMax = new Vector2(1f, 0f);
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

        // ================= 房间消息 =================

        /// <summary>房间相关的消息（不是列表那些）。</summary>
        private void OnRoomMessage(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "ROOM_CREATED":
                    Plugin.ResetWorldAnnounce();
                    _roomId = msg.Arg(0);
                    _roomName = "";
                    _roomHostId = MyId;   // 自己就是房主
                    _hint.text = Loc.T("房间已创建 · 房间 ID：「", "Room created · Room ID: “") + _roomId + Loc.T("」—— 把这个 ID 告诉朋友", "” — share this ID with your friend");
                    SendRoomMeta();       // 存档描述 + 截图（新游戏就没有）
                    RequestRoomInfo();
                    SetOpen(false);   // 先关弹窗（不然进游戏后玩家动不了）

                    if (!string.IsNullOrEmpty(_saveSlot))
                    {
                        // 先读档，等加载完成后再上传（之前 StartUpload 的 TCP 线程和 SaveLoader.Load
                        // 同时跑 → 偶尔加载出来的世界没有海蛟号 trucks=0）
                        _pendingUploadSlot = _saveSlot;
                        SaveLoader.Load(_saveSlot);
                    }
                    else
                    {
                        SaveLoader.StartNewGame();    // 新游戏 → 从头开始
                    }
                    break;

                case "ROOM_JOINED":
                    Plugin.ResetWorldAnnounce();
                    _roomId = msg.Arg(0);
                    _roomHostId = msg.IntArg(2);
                    _roomCount = msg.IntArg(4);
                    _roomMax = msg.IntArg(5);
                    _hint.text = Loc.T("已加入房间: ", "Joined room: ") + _roomId;
                    // 先把成员表清掉，等 ROOM_INFO 回来填
                    _members.Clear();
                    RequestRoomInfo();
                    break;

                case "ROOM_PENDING":
                    _hint.text = Loc.T("申请已发出，等房主批准…", "Request sent, waiting for the host to approve…");
                    break;

                case "ROOM_INFO_LINE":
                    // 服务器的顺序是：INFO_LINE → MEMBER* → APPLY* → INFO_END
                    // 所以在这里清空，后面的消息会把表重新填满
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
                    string name = msg.Arg(1);
                    if (pid > 0)
                    {
                        bool isNew = !_members.ContainsKey(pid);
                        _members[pid] = name;
                        _pending.Remove(pid);
                        RefreshRoomPage();
                    }
                    break;
                }

                case "ROOM_APPLY":
                {
                    int pid = msg.IntArg(0);
                    string name = msg.Arg(1);
                    if (pid > 0)
                    {
                        _pending[pid] = name;
                        if (!_infoRefreshing)
                        {
                            Toast(name + Loc.T(" 申请加入房间", " requested to join"));
                        }
                        RefreshRoomPage();
                    }
                    break;
                }

                case "ROOM_LEFT":
                {
                    int pid = msg.IntArg(0);
                    string name = msg.Arg(1);
                    if (_members.ContainsKey(pid))
                    {
                        _members.Remove(pid);
                    }
                    Toast(name + Loc.T(" 离开房间", " left the room"));
                    RefreshRoomPage();
                    break;
                }

                case "ROOM_DISSOLVED":
                    _downloading = false;
                    _uploading = false;
                    _roomId = null;
                    ClearWorldSession();
                    _roomName = null;
                    _members.Clear();
                    _pending.Clear();
                    _chatLines.Clear();
                    RefreshRoomPage();
                    Toast(Loc.T("房间已关闭: ", "Room closed: ") + Loc.Server(msg.Arg(0)));
                    break;

                case "SAVE_READY":
                    // 存档传好了。房主自己不用下，其他人自动下
                    if (MyId != _roomHostId && _downloadedRoom != _roomId)
                    {
                        StartDownload();
                    }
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

                case "CHAT":
                {
                    string who = msg.Arg(1);
                    string text = msg.Arg(2);
                    string line = who + ": " + text;
                    _chatLines.Add(line);
                    if (_chatLines.Count > MaxChatLines)
                    {
                        _chatLines.RemoveAt(0);
                    }
                    RefreshChat();
                    if (!_isOpen || !_roomPage.activeSelf)
                    {
                        Toast(line);
                    }
                    break;
                }
            }
        }

        /// <summary>我的 playerId（用来判断是不是自己）。</summary>
        private int MyId
        {
            get { return MyIdGetter != null ? MyIdGetter() : 0; }
        }

        private void RequestRoomInfo()
        {
            if (Sender != null)
            {
                Sender("ROOM_INFO", new string[0]);
            }
        }

        private void SendChat()
        {
            if (_chatInput == null || Sender == null)
            {
                return;
            }
            string text = _chatInput.text.Trim();
            if (text.Length == 0)
            {
                return;
            }
            Sender("CHAT", new[] { text });
            _chatInput.text = "";
        }

        private void Approve(int pid)
        {
            RemovePending(pid);
            if (Sender != null)
            {
                Sender("ROOM_APPROVE", new[] { pid.ToString() });
            }
        }

        private void Reject(int pid)
        {
            RemovePending(pid);
            if (Sender != null)
            {
                Sender("ROOM_REJECT", new[] { pid.ToString() });
            }
        }

        /// <summary>
        /// 把一条申请从队列里拿掉并刷新界面。
        /// 注意：这里不能马上重建 UI —— 我们就是被这一行上的按钮点进来的，
        /// 立刻 DestroyImmediate 正在被点击的按钮不安全。所以打个标记，下一帧再刷。
        /// </summary>
        private void RemovePending(int pid)
        {
            if (_pending.Remove(pid))
            {
                _roomPageDirty = true;
            }
        }

        // ================= 刷新界面 =================

        private void RefreshRoomPage()
        {
            if (_roomPage == null)
            {
                return;
            }

            if (!InRoom)
            {
                _roomInfoText.text = Loc.T("（不在房间里）", "(not in a room)");
                if (_roomIdText != null) { _roomIdText.text = ""; }
                _title.text = Loc.T("房间", "Room");
                _roomMembersText.text = "";
                _pendingLabel.text = "";
                RebuildPending();
                return;
            }

            string name = string.IsNullOrEmpty(_roomName) ? _roomId : _roomName;
            _roomInfoText.text = string.Format(Loc.T("{0}   ·   {1}/{2} 人", "{0}   ·   {1}/{2} players"), name, _roomCount, _roomMax);
            if (_roomIdText != null)
            {
                _roomIdText.text = Loc.T("房间 ID：", "Room ID: ") + _roomId;
            }
            if (_dissolveBtn != null)
            {
                _dissolveBtn.gameObject.SetActive(MyId == _roomHostId);   // 只有房主能解散
            }
            if (_saveLocalBtn != null)
            {
                // 只有"从别人那儿下载来的"存档才需要另存
                _saveLocalBtn.gameObject.SetActive(_downloadedRoom == _roomId);
            }
            _title.text = Loc.T("房间 · ", "Room · ") + _roomId;

            // 成员列表
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (KeyValuePair<int, string> kv in _members)
            {
                sb.Append(kv.Value);
                if (kv.Key == _roomHostId)
                {
                    sb.Append(Loc.T("  [房主]", "  [Host]"));
                }
                if (kv.Key == MyId)
                {
                    sb.Append(Loc.T("  (我)", "  (you)"));
                }
                sb.Append('\n');
            }
            _roomMembersText.text = sb.ToString();

            // 申请队列（只有房主会收到 ROOM_APPLY）
            if (_pending.Count == 0)
            {
                _pendingLabel.text = "";
            }
            else
            {
                _pendingLabel.text = Loc.T("有人申请加入：", "Join requests: ") + _pending.Count;
            }
            RebuildPending();
        }

        private void RebuildPending()
        {
            if (_pendingRoot == null)
            {
                return;
            }

            for (int i = _pendingRoot.childCount - 1; i >= 0; i--)
            {
                DestroyImmediate(_pendingRoot.GetChild(i).gameObject);
            }

            foreach (KeyValuePair<int, string> kv in _pending)
            {
                int pid = kv.Key;
                string name = kv.Value;

                GameObject row = new GameObject("PendingRow");
                row.transform.SetParent(_pendingRoot, false);

                HorizontalLayoutGroup h = row.AddComponent<HorizontalLayoutGroup>();
                h.childControlWidth = true;
                h.childControlHeight = true;
                h.childForceExpandWidth = false;
                h.childForceExpandHeight = true;
                h.spacing = 6f;

                Text t = MakeText(row.transform, name, 18, TextAnchor.MiddleLeft,
                    Vector2.zero, new Vector2(200f, 36f));
                LayoutElement le = t.gameObject.AddComponent<LayoutElement>();
                le.preferredWidth = 200f;
                le.preferredHeight = 36f;

                Button ok = MakeButton(row.transform, Loc.T("批准", "Approve"), Vector2.zero, new Vector2(80f, 36f),
                    () => Approve(pid), BtnKind.Primary);
                LayoutElement le2 = ok.gameObject.AddComponent<LayoutElement>();
                le2.preferredWidth = 80f;
                le2.preferredHeight = 36f;

                Button no = MakeButton(row.transform, Loc.T("拒绝", "Reject"), Vector2.zero, new Vector2(80f, 36f),
                    () => Reject(pid));
                LayoutElement le3 = no.gameObject.AddComponent<LayoutElement>();
                le3.preferredWidth = 80f;
                le3.preferredHeight = 36f;
            }
        }

        private void RefreshChat()
        {
            if (_chatText == null)
            {
                return;
            }

            int start = Mathf.Max(0, _chatLines.Count - ChatShownLines);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = start; i < _chatLines.Count; i++)
            {
                sb.Append(_chatLines[i]).Append('\n');
            }
            _chatText.text = sb.ToString();
        }

        /// <summary>把房间的临时存档另存一份到自己本地（永久）。</summary>
        private void DoSaveLocal()
        {
            if (string.IsNullOrEmpty(_roomId))
            {
                return;
            }

            string slot = SaveFiles.SaveCopy(_roomId);
            if (slot == null)
            {
                _hint.text = Loc.T("保存失败（临时存档读不出来）", "Save failed (can't read temp save)");
                return;
            }

            _hint.text = Loc.T("已另存到本地存档：「", "Saved to local save: “") + slot + Loc.T("」—— 主菜单里能看到它", "” — you can see it in the main menu");
            Toast(Loc.T("已保存为本地存档：", "Saved as local save: ") + slot);
            Plugin.Log.LogInfo("BZM: 临时存档另存为 " + slot);
        }

        // ================= 房主：保存后重传 =================

        private long _hostSlotFingerprint;
        private float _hostSlotTimer;

        /// <summary>
        /// 房主在游戏里按"保存游戏" → 房主的存档变了 → 重新传给服务器，
        /// 这样之后加入的人能拿到最新的世界。
        /// </summary>
        private void WatchHostSlot()
        {
            if (string.IsNullOrEmpty(_roomId) || MyId != _roomHostId)
            {
                return;
            }
            if (SaveLoadManager.main == null)
            {
                return;
            }

            _hostSlotTimer += Time.unscaledDeltaTime;
            if (_hostSlotTimer < 2f)
            {
                return;
            }
            _hostSlotTimer = 0f;

            string slot = SaveLoadManager.main.GetCurrentSlot();
            if (string.IsNullOrEmpty(slot))
            {
                return;
            }

            long fp = SaveFiles.Fingerprint(slot);
            if (fp == 0)
            {
                return;
            }
            if (_hostSlotFingerprint == 0)
            {
                _hostSlotFingerprint = fp;   // 记基线
                return;
            }
            if (fp == _hostSlotFingerprint)
            {
                return;
            }

            _hostSlotFingerprint = fp;
            Plugin.Log.LogInfo("BZM: 房主存档变了（" + slot + "）→ 重新上传");
            StartUpload(slot);
        }

        // ================= 右下角提示 =================

        private void Toast(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }
            _toastQueue.Enqueue(message);
        }

        private void UpdateToast()
        {
            if (_toastGo == null)
            {
                return;
            }

            float now = Time.unscaledTime;

            if (_toastGo.activeSelf && now < _toastUntil)
            {
                return;   // 还在显示中
            }

            if (_toastQueue.Count == 0)
            {
                if (_toastGo.activeSelf && now >= _toastUntil)
                {
                    _toastGo.SetActive(false);
                }
                return;
            }

            string msg = _toastQueue.Dequeue();
            _toastText.text = msg;
            _toastGo.SetActive(true);
            _toastUntil = now + 3.5f;   // 显示 3.5 秒
        }
    }
}
