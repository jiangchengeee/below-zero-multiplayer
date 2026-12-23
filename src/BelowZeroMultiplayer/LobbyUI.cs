using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>房间列表里的一行。</summary>
    public class RoomEntry
    {
        public string Id;
        public string Name;
        public int Count;
        public int Max;
        public string JoinMode;
        public bool Public;
        public string SaveName;
    }

    /// <summary>
    /// 大厅 / 房间的弹窗界面。
    ///
    /// 用 UGUI 画，不是 IMGUI（OnGUI 那个又丑又慢）。
    ///
    /// 页面：
    ///   大厅页  —— 搜索、房间列表、刷新、创建房间
    ///   创建页  —— 房间id、人数、加入方式、是否公开
    ///
    /// 这个 GameObject 由 Plugin 创建并 DontDestroyOnLoad，
    /// 所以"主菜单 → 进入存档"切场景时它不会被销毁。
    /// </summary>
    public partial class LobbyUI : MonoBehaviour
    {
        private const float RefWidth = 1920f;
        private const float RefHeight = 1080f;

        // ---- 由 Plugin 注入 ----
        /// <summary>发一条协议消息（Plugin 会接到 Net.Send 上）。</summary>
        public Action<string, string[]> Sender;
        /// <summary>现在连上服务器没有。</summary>
        public Func<bool> ConnectedGetter;
        /// <summary>我的名字（显示用）。</summary>
        public Func<string> PlayerNameGetter;
        /// <summary>我的 playerId（判断是不是自己）。</summary>
        public Func<int> MyIdGetter;

        // ---- 界面 ----
        private GameObject _panel;
        private uGUI_InputGroup _inputGroup;
        private Text _title;
        private Text _status;
        private Text _hint;

        private GameObject _lobbyPage;
        private GameObject _createPage;
        private Transform _roomListRoot;
        private InputField _searchInput;
        private InputField _createIdInput;
        private InputField _createNameInput;
        private Text _createSummary;

        // ---- 状态 ----
        private bool _isOpen;
        private readonly List<RoomEntry> _rooms = new List<RoomEntry>();
        private int _createMax = 4;
        private bool _createApply;
        private bool _createPublic = true;

        public bool IsOpen { get { return _isOpen; } }

        // ================= 字体 =================
        // UGUI 默认字体不含中文，直接显示会变成"豆腐块"。用系统字体。
        private static Font _font;

        public static Font UiFont
        {
            get
            {
                if (_font != null)
                {
                    return _font;
                }

                _font = Font.CreateDynamicFontFromOSFont(new[]
                {
                    "PingFang SC", "Hiragino Sans GB", "Microsoft YaHei", "SimHei", "Arial Unicode MS"
                }, 24);

                if (_font == null)
                {
                    _font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                }

                return _font;
            }
        }

        // ================= 生命周期 =================

        private void Awake()
        {
            BuildCanvas();
            BuildPanel();
            SetOpen(false);
        }

        private void BuildCanvas()
        {
            Canvas canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;

            CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(RefWidth, RefHeight);
            scaler.matchWidthOrHeight = 0.5f;

            gameObject.AddComponent<GraphicRaycaster>();
        }

        private GameObject _ownEventSystem;

        /// <summary>
        /// 确保有一个 EventSystem 在用 —— 优先用游戏自己的（FPSInputModule）。
        ///
        /// 为什么不能自己建一个长期用着：
        ///   EventSystem.current 返回的是 m_EventSystems[0]（第一个启用的那个）。
        ///   我们在启动时建一个的话，它会排在游戏自己的前面 → 两个事件系统同时处理鼠标，
        ///   你点我们的按钮，另一个还顺带把点传给了游戏菜单（结果点一下开了个新游戏）。
        /// 所以：只在游戏真的没有 EventSystem 的时候才补一个，有了就把我们那个删掉。
        /// </summary>
        private void EnsureEventSystem()
        {
            bool gameHasOne = false;
            EventSystem[] all = FindObjectsOfType<EventSystem>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].gameObject != _ownEventSystem)
                {
                    gameHasOne = true;
                    break;
                }
            }

            if (gameHasOne)
            {
                if (_ownEventSystem != null)
                {
                    Destroy(_ownEventSystem);
                    _ownEventSystem = null;
                }
                return;
            }

            if (EventSystem.current != null)
            {
                return;
            }

            GameObject es = new GameObject("BZM_EventSystem");
            es.AddComponent<EventSystem>();
            es.AddComponent<StandaloneInputModule>();
            DontDestroyOnLoad(es);
            if (es.GetComponent<SceneCleanerPreserve>() == null)
            {
                es.AddComponent<SceneCleanerPreserve>();
            }
            _ownEventSystem = es;
        }

        private void BuildPanel()
        {
            _panel = new GameObject("Panel");
            _panel.transform.SetParent(transform, false);

            RectTransform rt = _panel.AddComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = new Vector2(1000f, 640f);

            Image bg = _panel.AddComponent<Image>();
            bg.color = new Color(0f, 0f, 0f, 0.82f);

            // 挂上游戏自己的"界面接管输入"组件（我们继承了它，见 BzmInputGroup）：
            // Select() 会一次性做完三件事 —— 解锁光标、锁住移动、锁住视角（相机）。
            BzmInputGroup group = _panel.AddComponent<BzmInputGroup>();
            group.Raycaster = GetComponent<GraphicRaycaster>();   // 用我们 Canvas 的 raycaster
            _inputGroup = group;

            _title = MakeText(_panel.transform, "大厅", 34, TextAnchor.MiddleLeft,
                new Vector2(-380f, 288f), new Vector2(400f, 50f));

            _status = MakeText(_panel.transform, "", 18, TextAnchor.MiddleRight,
                new Vector2(340f, 288f), new Vector2(360f, 40f));
            _status.color = new Color(1f, 1f, 1f, 0.55f);

            _hint = MakeText(_panel.transform, "", 18, TextAnchor.MiddleCenter,
                new Vector2(0f, -292f), new Vector2(900f, 40f));
            _hint.color = new Color(1f, 0.85f, 0.4f, 0.95f);

            BuildLobbyPage();
            BuildCreatePage();
            BuildRoomPage();
            BuildToast();
            ShowPage(_lobbyPage);
        }

        // ---------------- 大厅页 ----------------

        private void BuildLobbyPage()
        {
            _lobbyPage = new GameObject("LobbyPage");
            _lobbyPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _lobbyPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            _searchInput = MakeInput(_lobbyPage.transform, "输入房间 ID 搜索…",
                new Vector2(-240f, 210f), new Vector2(480f, 44f));

            MakeButton(_lobbyPage.transform, "搜索", new Vector2(60f, 210f), new Vector2(120f, 44f),
                () => RequestRoomList(_searchInput.text));

            MakeButton(_lobbyPage.transform, "刷新", new Vector2(200f, 210f), new Vector2(120f, 44f),
                () => RequestRoomList(null));

            MakeButton(_lobbyPage.transform, "创建房间", new Vector2(370f, 210f), new Vector2(150f, 44f),
                () => ShowPage(_createPage));

            // 房间列表容器
            GameObject listRoot = new GameObject("RoomList");
            listRoot.transform.SetParent(_lobbyPage.transform, false);
            RectTransform lrt = listRoot.AddComponent<RectTransform>();
            lrt.anchorMin = new Vector2(0f, 0f);
            lrt.anchorMax = new Vector2(1f, 1f);
            lrt.offsetMin = new Vector2(50f, 60f);
            lrt.offsetMax = new Vector2(-50f, -60f);

            VerticalLayoutGroup vlg = listRoot.AddComponent<VerticalLayoutGroup>();
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.spacing = 6f;
            vlg.padding = new RectOffset(0, 0, 0, 0);

            _roomListRoot = listRoot.transform;

            MakeText(_roomListRoot, "（还没有房间，点右上角「创建房间」建一个）", 20,
                TextAnchor.MiddleCenter, Vector2.zero, new Vector2(800f, 40f));
        }

        // ---------------- 创建页 ----------------

        private void BuildCreatePage()
        {
            _createPage = new GameObject("CreatePage");
            _createPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _createPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            float y = 210f;

            MakeText(_createPage.transform, "房间 ID", 20, TextAnchor.MiddleRight,
                new Vector2(-260f, y), new Vector2(160f, 44f));
            _createIdInput = MakeInput(_createPage.transform, "别人靠这个找你的房间",
                new Vector2(120f, y), new Vector2(480f, 44f));

            y -= 70f;
            MakeText(_createPage.transform, "房间名", 20, TextAnchor.MiddleRight,
                new Vector2(-260f, y), new Vector2(160f, 44f));
            _createNameInput = MakeInput(_createPage.transform, "显示在列表里的名字",
                new Vector2(120f, y), new Vector2(480f, 44f));

            y -= 80f;
            MakeText(_createPage.transform, "人数上限", 20, TextAnchor.MiddleRight,
                new Vector2(-260f, y), new Vector2(160f, 44f));
            MakeButton(_createPage.transform, "2 人", new Vector2(20f, y), new Vector2(100f, 44f),
                () => { _createMax = 2; RefreshCreateSummary(); });
            MakeButton(_createPage.transform, "3 人", new Vector2(140f, y), new Vector2(100f, 44f),
                () => { _createMax = 3; RefreshCreateSummary(); });
            MakeButton(_createPage.transform, "4 人", new Vector2(260f, y), new Vector2(100f, 44f),
                () => { _createMax = 4; RefreshCreateSummary(); });

            y -= 70f;
            MakeText(_createPage.transform, "加入方式", 20, TextAnchor.MiddleRight,
                new Vector2(-260f, y), new Vector2(160f, 44f));
            MakeButton(_createPage.transform, "直接加入", new Vector2(20f, y), new Vector2(160f, 44f),
                () => { _createApply = false; RefreshCreateSummary(); });
            MakeButton(_createPage.transform, "申请加入", new Vector2(210f, y), new Vector2(160f, 44f),
                () => { _createApply = true; RefreshCreateSummary(); });

            y -= 70f;
            MakeText(_createPage.transform, "是否公开", 20, TextAnchor.MiddleRight,
                new Vector2(-260f, y), new Vector2(160f, 44f));
            MakeButton(_createPage.transform, "公开", new Vector2(20f, y), new Vector2(160f, 44f),
                () => { _createPublic = true; RefreshCreateSummary(); });
            MakeButton(_createPage.transform, "不公开", new Vector2(210f, y), new Vector2(160f, 44f),
                () => { _createPublic = false; RefreshCreateSummary(); });

            MakeButton(_createPage.transform, "← 返回", new Vector2(-400f, 210f), new Vector2(130f, 44f),
                () => ShowPage(_lobbyPage));

            // 当前选择的回显 —— 点了按钮得让人看见"变了"
            _createSummary = MakeText(_createPage.transform, "", 20, TextAnchor.MiddleCenter,
                new Vector2(0f, -170f), new Vector2(880f, 40f));
            _createSummary.color = new Color(1f, 0.9f, 0.5f, 1f);
            RefreshCreateSummary();

            MakeButton(_createPage.transform, "开始创建", new Vector2(0f, -240f), new Vector2(260f, 56f),
                DoCreateRoom);
        }

        /// <summary>把"当前选了什么"写在界面上（不然点按钮没反馈）。</summary>
        private void RefreshCreateSummary()
        {
            if (_createSummary == null)
            {
                return;
            }
            _createSummary.text = string.Format("当前：{0} 人  ·  {1}  ·  {2}",
                _createMax,
                _createApply ? "申请加入" : "直接加入",
                _createPublic ? "公开" : "不公开");
        }

        // ================= 页面切换 =================

        private void ShowPage(GameObject page)
        {
            _lobbyPage.SetActive(page == _lobbyPage);
            _createPage.SetActive(page == _createPage);
            if (_roomPage != null)
            {
                _roomPage.SetActive(page == _roomPage);
            }

            if (page == _createPage)
            {
                _title.text = "创建房间";
            }
            else if (page == _roomPage)
            {
                _title.text = "房间";
            }
            else
            {
                _title.text = "大厅";
            }

            if (page == _roomPage)
            {
                RefreshRoomPage();
            }
        }

        // ================= 开 / 关 =================

        public void Toggle()
        {
            SetOpen(!_isOpen);
        }

        public void SetOpen(bool open)
        {
            _panel.SetActive(open);
            _isOpen = open;

            if (open)
            {
                EnsureEventSystem();

                if (FPSInputModule.current != null)
                {
                    // lockMovement = true：弹窗开着的时候 WASD 不会让玩家游走
                    _inputGroup.Select(true);
                }
                else
                {
                    ReleaseCursor();   // 兜底：没有 FPSInputModule 就自己解锁
                }

                // 兜底：直接把玩家的操控关掉（游戏自己冻玩家也用它）
                if (Player.main != null && Player.main.playerController != null)
                {
                    Player.main.playerController.inputEnabled = false;
                }

                LogDiag("打开面板");

                _hint.text = "";
                if (InRoom)
                {
                    ShowPage(_roomPage);
                    RequestRoomInfo();     // 顺便刷新一下成员表
                }
                else
                {
                    ShowPage(_lobbyPage);
                    RequestRoomList(null); // 一打开就去要房间列表
                }
            }
            else if (Player.main != null)
            {
                _inputGroup.Deselect();   // 把光标/移动/视角还给游戏

                // 只有"没有别的界面在接管输入"时，才把光标锁回游戏视角。
                // 反例：弹窗开着的时候按了 ESC（暂停菜单），那时输入权已经被
                // 游戏抢走了（lastGroup 变成暂停菜单的组）。
                // 这时候再把 lockCursor 设成 true，ESC 菜单就点不动了 —— 鼠标不见了。
                bool otherGroupActive = FPSInputModule.current != null
                                        && FPSInputModule.current.lastGroup != null
                                        && FPSInputModule.current.lastGroup != _inputGroup;

                if (!otherGroupActive)
                {
                    GrabCursor();
                }

                if (Player.main.playerController != null)
                {
                    Player.main.playerController.inputEnabled = true;
                }
            }
        }

        /// <summary>把"为什么输入没锁住 / 中文打不进来"要看的几个值打到日志里。</summary>
        private void LogDiag(string tag)
        {
            if (Plugin.Log == null)
            {
                return;
            }

            string cursorLock = "null";
            try { cursorLock = UWE.Utils.lockCursor.ToString(); } catch { }

            string lockMove = "null";
            if (FPSInputModule.current != null)
            {
                lockMove = FPSInputModule.current.lockMovement.ToString();
            }

            string inputEnabled = "null";
            if (Player.main != null && Player.main.playerController != null)
            {
                inputEnabled = Player.main.playerController.inputEnabled.ToString();
            }

            Plugin.Log.LogInfo(
                $"BZM-DIAG[{tag}] lockCursor={cursorLock} lockMovement={lockMove} inputEnabled={inputEnabled}" +
                $" ime={Input.imeCompositionMode} comp='{Input.compositionString}'" +
                $" 输入框聚焦={(EventSystem.current != null && EventSystem.current.currentSelectedGameObject != null)}");
        }

        /// <summary>
        /// 解锁光标。注意**不能**直接设 Cursor.lockState ——
        /// 游戏有自己的开关 UWE.Utils.lockCursor，而且 AvatarInputHandler.Update 里
        /// "按一下鼠标就把 lockCursor 设回 true"，
        /// 所以你一点按钮，光标立刻又被锁回去（后续点击全打偏）。
        /// 所以开弹窗期间每帧都要压一次（见 LateUpdate）。
        /// </summary>
        public void ReleaseCursor()
        {
            UWE.Utils.alwaysLockCursor = false;
            UWE.Utils.lockCursor = false;
        }

        /// <summary>把光标交还给游戏（回到游戏视角时才需要）。</summary>
        public void GrabCursor()
        {
            UWE.Utils.lockCursor = true;
        }

        private void LateUpdate()
        {
            // AvatarInputHandler.Update 里：按鼠标 → lockCursor = true。
            // 我们在 Update 之后、渲染之前再压回 false，光标才不会又被锁住。
            if (_isOpen && UWE.Utils.lockCursor)
            {
                UWE.Utils.lockCursor = false;
            }
        }

        private void Update()
        {
            UpdateToast();

            if (_roomPageDirty)
            {
                _roomPageDirty = false;
                RefreshRoomPage();
            }

            if (_isOpen && _status != null)
            {
                bool on = ConnectedGetter != null && ConnectedGetter();
                string who = PlayerNameGetter != null ? PlayerNameGetter() : "";
                _status.text = (on ? "已连接" : "未连接") + "  ·  " + who;
            }
        }

        // ================= 跟服务器打交道 =================

        private void RequestRoomList(string search)
        {
            _rooms.Clear();
            ClearRoomListUi();

            if (Sender == null)
            {
                return;
            }

            if (string.IsNullOrEmpty(search))
            {
                Sender("ROOM_LIST", new string[0]);
            }
            else
            {
                Sender("ROOM_LIST", new[] { search.Trim() });
            }
        }

        private void DoCreateRoom()
        {
            string id = _createIdInput != null ? _createIdInput.text.Trim() : "";
            string name = _createNameInput != null ? _createNameInput.text.Trim() : "";

            if (string.IsNullOrEmpty(id))
            {
                _hint.text = "房间 ID 不能为空";
                return;
            }
            if (Sender == null)
            {
                return;
            }

            _hint.text = "正在创建…";
            Sender("ROOM_CREATE", new[]
            {
                id,
                name,
                _createMax.ToString(),
                _createApply ? "apply" : "open",
                _createPublic ? "1" : "0",
                ""   // 存档名暂时留空（等 L1 存档传输）
            });
        }

        /// <summary>服务器发来的消息（主线程调用）。</summary>
        public void OnServerMessage(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "ROOM_ITEM":
                    if (msg.Args.Length >= 7)
                    {
                        _rooms.Add(new RoomEntry
                        {
                            Id = msg.Arg(0),
                            Name = msg.Arg(1),
                            Count = msg.IntArg(2),
                            Max = msg.IntArg(3),
                            JoinMode = msg.Arg(4),
                            Public = msg.BoolArg(5),
                            SaveName = msg.Arg(6),
                        });
                    }
                    break;

                case "ROOM_LIST_END":
                    RebuildRoomList();
                    break;

                case "ERROR":
                    _hint.text = msg.Arg(0);
                    break;

                default:
                    OnRoomMessage(msg);   // 其余（房间/聊天/成员/申请…)交给 LobbyUI.Room.cs
                    break;
            }
        }

        // ================= 房间列表 UI =================

        private void ClearRoomListUi()
        {
            for (int i = _roomListRoot.childCount - 1; i >= 0; i--)
            {
                DestroyImmediate(_roomListRoot.GetChild(i).gameObject);
            }
        }

        private void RebuildRoomList()
        {
            ClearRoomListUi();

            if (_rooms.Count == 0)
            {
                MakeText(_roomListRoot, "没有找到房间", 20, TextAnchor.MiddleCenter,
                    Vector2.zero, new Vector2(800f, 40f));
                return;
            }

            foreach (RoomEntry r in _rooms)
            {
                RoomEntry captured = r;
                string label = string.Format("{0}  （{1}/{2}）  {3}  {4}",
                    r.Name, r.Count, r.Max,
                    r.JoinMode == "apply" ? "申请加入" : "直接加入",
                    r.Public ? "公开" : "不公开");

                Button b = MakeButton(_roomListRoot, label, Vector2.zero, new Vector2(820f, 44f),
                    () => OnClickRoom(captured));
            }
        }

        private void OnClickRoom(RoomEntry r)
        {
            if (Sender == null)
            {
                return;
            }
            _hint.text = "正在加入: " + r.Name;
            Sender("ROOM_JOIN", new[] { r.Id });
        }

        // ================= 造界面 =================

        public static Text MakeText(Transform parent, string text, int fontSize,
            TextAnchor align, Vector2 anchoredPos, Vector2 size)
        {
            GameObject go = new GameObject("Text");
            go.transform.SetParent(parent, false);

            Text t = go.AddComponent<Text>();
            t.font = UiFont;
            t.fontSize = fontSize;
            t.color = Color.white;
            t.alignment = align;
            t.text = text;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            return t;
        }

        public static Button MakeButton(Transform parent, string label, Vector2 anchoredPos,
            Vector2 size, Action onClick)
        {
            GameObject go = new GameObject("Button");
            go.transform.SetParent(parent, false);

            Image img = go.AddComponent<Image>();
            img.color = new Color(0.18f, 0.43f, 0.78f, 0.92f);

            Button b = go.AddComponent<Button>();
            b.targetGraphic = img;

            if (onClick != null)
            {
                b.onClick.AddListener(() => onClick());
            }

            Text t = MakeText(go.transform, label, 20, TextAnchor.MiddleCenter, Vector2.zero, size);
            RectTransform trt = t.GetComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = Vector2.zero;
            trt.offsetMax = Vector2.zero;

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            return b;
        }

        public static InputField MakeInput(Transform parent, string placeholder,
            Vector2 anchoredPos, Vector2 size)
        {
            GameObject go = new GameObject("Input");
            go.transform.SetParent(parent, false);

            Image bg = go.AddComponent<Image>();
            bg.color = new Color(1f, 1f, 1f, 0.10f);

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            Text ph = MakeText(go.transform, placeholder, 18, TextAnchor.MiddleLeft, Vector2.zero, size);
            ph.color = new Color(1f, 1f, 1f, 0.35f);
            Stretch(ph.GetComponent<RectTransform>(), 12f);

            Text txt = MakeText(go.transform, "", 18, TextAnchor.MiddleLeft, Vector2.zero, size);
            txt.color = Color.white;
            Stretch(txt.GetComponent<RectTransform>(), 12f);

            InputField f = go.AddComponent<InputField>();
            f.textComponent = txt;
            f.placeholder = ph;
            f.lineType = InputField.LineType.SingleLine;

            return f;
        }

        /// <summary>把 RectTransform 拉满父节点，左右各留 pad 的边距。</summary>
        private static void Stretch(RectTransform rt, float pad)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = new Vector2(pad, 0f);
            rt.offsetMax = new Vector2(-pad, 0f);
        }
    }
}
