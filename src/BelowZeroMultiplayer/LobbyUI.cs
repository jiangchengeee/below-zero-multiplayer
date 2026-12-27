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
        public string Status;
        public string Role;
        public string Access;
        public int CreatorPid;
        public long LastPlayed;
        public string CreatorIdentity;
        public long BaseBytes;
        public int BaseFiles;
        public string SaveSummary;
        public string SaveIcons;
        public bool HasScreenshot;
        public string CreatorName;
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
        /// <summary>拿 Net 实例（存档要走 TCP 专用连接时要用 Host/Port）。</summary>
        public Func<Net> NetGetter;

        // ---- 界面 ----
        private GameObject _panel;
        private uGUI_InputGroup _inputGroup;
        private Text _title;
        private Text _status;
        private Text _hint;

        private GameObject _detailPage;
        private Text _detailName, _detailSub, _detailTags, _detailSaveName, _detailSaveMeta, _detailPlayersLabel, _detailMembers;
        private RawImage _detailShot;
        private Text _detailGlyph;
        private GameObject _detailIconsRoot;
        private RoomEntry _detailRoom;
        private sealed class DetailMemberEntry
        {
            public string Name;
            public string Role;
            public bool Online;
        }
        private readonly List<DetailMemberEntry> _detailMemberEntries =
            new List<DetailMemberEntry>();
        private Transform _detailMemberRoot;
#if BZM_E2E
        private bool _previewDetail;
#endif

        private GameObject _lobbyPage;
        private GameObject _createPage;
        private Transform _roomListRoot;
        private InputField _searchInput;
        private InputField _createNameInput;
        private Text _createSummary;
        private readonly List<Button> _maxButtons = new List<Button>();
        private readonly List<Button> _applyButtons = new List<Button>();
        private readonly List<Button> _publicButtons = new List<Button>();

        // ---- 状态 ----
        private bool _isOpen;
        private uGUI_MainMenu _hiddenMainMenu;
        private CanvasGroup _hiddenMainMenuCanvas;
        private float _hiddenMainMenuAlpha;
        private FlashingLightsDisclaimer _hiddenDisclaimer;
        private CanvasGroup _hiddenDisclaimerCanvas;
        private float _hiddenDisclaimerAlpha;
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
            _locSeen = Loc.CurrentLanguage;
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
            bg.sprite = UiStyle.Rounded;
            bg.type = Image.Type.Sliced;
            bg.color = UiStyle.PanelBg;

            AddOutline(_panel.transform);

            // 挂上游戏自己的"界面接管输入"组件（我们继承了它，见 BzmInputGroup）：
            // Select() 会一次性做完三件事 —— 解锁光标、锁住移动、锁住视角（相机）。
            BzmInputGroup group = _panel.AddComponent<BzmInputGroup>();
            group.Raycaster = GetComponent<GraphicRaycaster>();   // 用我们 Canvas 的 raycaster
            _inputGroup = group;

            // 标题（左上）
            _title = MakeText(_panel.transform, Loc.T("大厅", "Lobby"), 30, TextAnchor.MiddleLeft,
                new Vector2(-200f, 268f), new Vector2(560f, 44f));
            _title.color = UiStyle.Accent;

            // 状态（标题栏右边）
            _status = MakeText(_panel.transform, "", 16, TextAnchor.MiddleRight,
                new Vector2(280f, 268f), new Vector2(300f, 30f));
            _status.color = UiStyle.TextDim;

            // 关闭按钮（右上角）
            MakeButton(_panel.transform, "✕", new Vector2(465f, 276f), new Vector2(36f, 36f),
                () => SetOpen(false));

            // 标题栏下的分隔线
            MakeLine(_panel.transform, new Vector2(0f, 236f), new Vector2(960f, 1.5f), UiStyle.Border);

            // 底部提示
            _hint = MakeText(_panel.transform, "", 18, TextAnchor.MiddleCenter,
                new Vector2(0f, -292f), new Vector2(940f, 30f));
            _hint.color = UiStyle.Warn;

            BuildLobbyPage();
            BuildCreatePage();
            BuildSavePickPage();
            BuildRoomPage();
            BuildDetailPage();
            BuildMyRoomsPage();
            BuildTransferPage();
            BuildToast();
            ShowPage(_lobbyPage);
        }

        /// <summary>给一块区域加圆角描边（不挡点击）。</summary>
        private static void AddOutline(Transform parent)
        {
            GameObject go = new GameObject("Outline");
            go.transform.SetParent(parent, false);

            Image img = go.AddComponent<Image>();
            img.sprite = UiStyle.Outline;
            img.type = Image.Type.Sliced;
            img.color = UiStyle.Border;
            img.raycastTarget = false;

            StretchAll(go.GetComponent<RectTransform>());
        }

        private static void StretchAll(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        private static void MakeLine(Transform parent, Vector2 pos, Vector2 size, Color color)
        {
            GameObject go = new GameObject("Line");
            go.transform.SetParent(parent, false);

            Image img = go.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false;

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
        }

        /// <summary>表单左侧的标签。</summary>
        private static Text MakeLabel(Transform parent, string text, Vector2 pos)
        {
            Text t = MakeText(parent, text, 18, TextAnchor.MiddleRight, pos, new Vector2(160f, 44f));
            t.color = UiStyle.TextDim;
            return t;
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

            _searchInput = MakeInput(_lobbyPage.transform, Loc.T("输入完整房间 ID 搜索…", "Search exact room ID…"),
                new Vector2(-225f, 210f), new Vector2(510f, 44f));

            MakeButton(_lobbyPage.transform, Loc.T("搜索", "Search"), new Vector2(15f, 210f), new Vector2(95f, 44f),
                () => RequestRoomList(_searchInput.text));

            MakeButton(_lobbyPage.transform, Loc.T("刷新", "Refresh"), new Vector2(120f, 210f), new Vector2(95f, 44f),
                () => RequestRoomList(null));

            MakeButton(_lobbyPage.transform, Loc.T("创建房间", "Create room"), new Vector2(245f, 210f), new Vector2(130f, 44f),
                () => ShowPage(_createPage), BtnKind.Primary);
            MakeButton(_lobbyPage.transform, Loc.T("我的房间", "My rooms"), new Vector2(385f, 210f), new Vector2(130f, 44f),
                () => OpenMyRooms());

            // 房间列表容器
            GameObject listRoot = new GameObject("RoomList");
            listRoot.transform.SetParent(_lobbyPage.transform, false);
            RectTransform lrt = listRoot.AddComponent<RectTransform>();
            lrt.anchorMin = new Vector2(0f, 0f);
            lrt.anchorMax = new Vector2(1f, 1f);
            lrt.offsetMin = new Vector2(50f, 60f);
            lrt.offsetMax = new Vector2(-50f, -144f);

            VerticalLayoutGroup vlg = listRoot.AddComponent<VerticalLayoutGroup>();
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.spacing = 6f;
            vlg.padding = new RectOffset(0, 0, 0, 0);

            _roomListRoot = listRoot.transform;

            Text empty = MakeText(_roomListRoot, Loc.T("还没有公开房间 —— 可以创建一个，或按完整 ID 搜索", "No public rooms yet — create one or search by exact ID"), 18,
                TextAnchor.MiddleCenter, Vector2.zero, new Vector2(800f, 40f));
            empty.color = UiStyle.TextDim;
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

            // 房间 ID 由服务器分配（建好之后显示出来），这里只让玩家起名字
            MakeLabel(_createPage.transform, Loc.T("房间名", "Room name"), new Vector2(-260f, y));
            _createNameInput = MakeInput(_createPage.transform, Loc.T("输入房间名", "Enter a room name"),
                new Vector2(120f, y), new Vector2(480f, 44f));

            y -= 66f;
            MakeLabel(_createPage.transform, Loc.T("存档", "Save"), new Vector2(-260f, y));
            MakeButton(_createPage.transform, Loc.T("选择存档…", "Choose save…"), new Vector2(20f, y), new Vector2(140f, 40f),
                () => ShowPage(_savePickPage));
            _saveDescText = MakeText(_createPage.transform, "", 15, TextAnchor.MiddleLeft,
                new Vector2(270f, y), new Vector2(370f, 40f));
            _saveDescText.color = UiStyle.TextDim;
            y -= 66f;
            MakeLabel(_createPage.transform, Loc.T("人数上限", "Max players"), new Vector2(-260f, y));
            _maxButtons.Clear();
            for (int i = 0; i < 3; i++)
            {
                int n = i + 2;
                _maxButtons.Add(MakeButton(_createPage.transform, n + Loc.T(" 人", " players"),
                    new Vector2(20f + i * 120f, y), new Vector2(100f, 44f),
                    () => { _createMax = n; RefreshCreateSummary(); }));
            }

            y -= 66f;
            MakeLabel(_createPage.transform, Loc.T("加入方式", "Join mode"), new Vector2(-260f, y));
            _applyButtons.Clear();
            _applyButtons.Add(MakeButton(_createPage.transform, Loc.T("直接加入", "Open"), new Vector2(20f, y), new Vector2(160f, 44f),
                () => { _createApply = false; RefreshCreateSummary(); }));
            _applyButtons.Add(MakeButton(_createPage.transform, Loc.T("申请加入", "Apply"), new Vector2(210f, y), new Vector2(160f, 44f),
                () => { _createApply = true; RefreshCreateSummary(); }));

            y -= 66f;
            MakeLabel(_createPage.transform, Loc.T("是否公开", "Visibility"), new Vector2(-260f, y));
            _publicButtons.Clear();
            _publicButtons.Add(MakeButton(_createPage.transform, Loc.T("公开", "Public"), new Vector2(20f, y), new Vector2(160f, 44f),
                () => { _createPublic = true; RefreshCreateSummary(); }));
            _publicButtons.Add(MakeButton(_createPage.transform, Loc.T("不公开", "Private"), new Vector2(210f, y), new Vector2(160f, 44f),
                () => { _createPublic = false; RefreshCreateSummary(); }));

            MakeButton(_createPage.transform, Loc.T("← 返回", "← Back"), new Vector2(-400f, 210f), new Vector2(130f, 44f),
                () => ShowPage(_lobbyPage));

            // 当前选择的回显 —— 点了按钮得让人看见"变了"
            _createSummary = MakeText(_createPage.transform, "", 18, TextAnchor.MiddleCenter,
                new Vector2(0f, -150f), new Vector2(880f, 40f));
            _createSummary.color = UiStyle.TextDim;
            RefreshCreateSummary();

            Text idNote = MakeText(_createPage.transform, Loc.T("房间 ID 由服务器自动分配 · 建好后显示在房间页里", "Room ID is assigned by the server · shown in the room page after creation"),
                16, TextAnchor.MiddleCenter, new Vector2(0f, -196f), new Vector2(880f, 26f));
            idNote.color = UiStyle.TextDim;

            MakeButton(_createPage.transform, Loc.T("开始创建", "Create"), new Vector2(0f, -240f), new Vector2(260f, 56f),
                DoCreateRoom, BtnKind.Primary);
        }

        /// <summary>把"当前选了什么"写在界面上（不然点按钮没反馈）。</summary>
        private void RefreshCreateSummary()
        {
            for (int i = 0; i < _maxButtons.Count; i++)
            {
                SetButtonActive(_maxButtons[i], i + 2 == _createMax);
            }
            if (_applyButtons.Count == 2)
            {
                SetButtonActive(_applyButtons[0], !_createApply);
                SetButtonActive(_applyButtons[1], _createApply);
            }
            if (_publicButtons.Count == 2)
            {
                SetButtonActive(_publicButtons[0], _createPublic);
                SetButtonActive(_publicButtons[1], !_createPublic);
            }

            if (_createSummary == null)
            {
                return;
            }
            _createSummary.text = string.Format(Loc.T("当前：{0} 人  ·  {1}  ·  {2}", "Current: {0} players  ·  {1}  ·  {2}"),
                _createMax,
                _createApply ? Loc.T("申请加入", "Apply") : Loc.T("直接加入", "Open"),
                _createPublic ? Loc.T("公开", "Public") : Loc.T("不公开", "Private"));
        }

        /// <summary>按钮的"选中"状态：亮青底 + 深色字。</summary>
        private static void SetButtonActive(Button b, bool on)
        {
            if (b == null)
            {
                return;
            }
            Image img = b.GetComponent<Image>();
            if (img != null)
            {
                img.color = on ? UiStyle.Accent : UiStyle.Btn;
            }
            Text t = b.GetComponentInChildren<Text>();
            if (t != null)
            {
                t.color = on ? UiStyle.OnAccent : UiStyle.Text;
            }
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
            if (_savePickPage != null)
            {
                _savePickPage.SetActive(page == _savePickPage);
            }
            if (_detailPage != null)
            {
                _detailPage.SetActive(page == _detailPage);
            }
            if (_myRoomsPage != null) _myRoomsPage.SetActive(page == _myRoomsPage);
            if (_transferPage != null) _transferPage.SetActive(page == _transferPage);

            if (page == _detailPage)
            {
                _title.text = Loc.T("房间详情", "Room details");
            }
            else if (page == _createPage)
            {
                _title.text = Loc.T("创建房间", "Create room");
            }
            else if (page == _roomPage)
            {
                _title.text = Loc.T("房间", "Room");
            }
            else if (page == _savePickPage)
            {
                _title.text = Loc.T("选择存档", "Choose save");
            }
            else if (page == _myRoomsPage)
            {
                _title.text = Loc.T("我的房间", "My rooms");
            }
            else if (page == _transferPage)
            {
                _title.text = Loc.T("转让房主", "Transfer host");
            }
            else
            {
                _title.text = Loc.T("大厅", "Lobby");
            }

            if (page == _createPage || page == _savePickPage)
            {
                RefreshSaveSlots();   // 每次都重新扫一遍本地存档
            }
            if (page == _savePickPage)
            {
                RebuildSavePickList();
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
            SetUnderlyingMenuVisible(!open);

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
#if BZM_E2E
                if (_previewRoom)
                {
                    ShowPage(_roomPage);
                }
                else if (HasActiveSession)
#else
                if (HasActiveSession)
#endif
                {
                    ShowPage(_roomPage);
                    if (IsInWorldSession) RequestRoomMembers(RoomId);
                    else RequestRoomInfo();
                }
                else
                {
                    ShowPage(_lobbyPage);
                    RequestRoomList(null);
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

        /// <summary>
        /// 原版开始界面与开场警告会叠在 ScreenSpaceOverlay UGUI 之上，并且
        /// 可能延迟淡入或重新启用。弹窗打开期间持续隐藏，关闭后原样恢复；
        /// 不修改原版提示内容或计时逻辑。
        /// </summary>
        private void SetUnderlyingMenuVisible(bool visible)
        {
            if (visible)
            {
                if (_hiddenMainMenuCanvas != null)
                    _hiddenMainMenuCanvas.alpha = _hiddenMainMenuAlpha;
                if (_hiddenMainMenu != null) _hiddenMainMenu.enabled = true;
                if (_hiddenDisclaimerCanvas != null)
                    _hiddenDisclaimerCanvas.alpha = _hiddenDisclaimerAlpha;
                if (_hiddenDisclaimer != null) _hiddenDisclaimer.enabled = true;
                _hiddenMainMenu = null;
                _hiddenMainMenuCanvas = null;
                _hiddenDisclaimer = null;
                _hiddenDisclaimerCanvas = null;
                return;
            }

            uGUI_MainMenu menu = uGUI_MainMenu.main;
            if (menu != null && menu != _hiddenMainMenu)
            {
                _hiddenMainMenu = menu;
                _hiddenMainMenuCanvas = menu.GetComponent<CanvasGroup>();
                if (_hiddenMainMenuCanvas != null)
                    _hiddenMainMenuAlpha = _hiddenMainMenuCanvas.alpha;
            }
            if (_hiddenMainMenuCanvas != null &&
                _hiddenMainMenuCanvas.alpha != 0f)
                _hiddenMainMenuCanvas.alpha = 0f;
            if (_hiddenMainMenu != null && _hiddenMainMenu.enabled)
                _hiddenMainMenu.enabled = false;
            if (_hiddenDisclaimer == null)
            {
                _hiddenDisclaimer = FindObjectOfType<FlashingLightsDisclaimer>();
                if (_hiddenDisclaimer != null)
                {
                    _hiddenDisclaimerCanvas =
                        _hiddenDisclaimer.GetComponent<CanvasGroup>();
                    if (_hiddenDisclaimerCanvas != null)
                    {
                        _hiddenDisclaimerAlpha = _hiddenDisclaimerCanvas.alpha;
                        _hiddenDisclaimerCanvas.alpha = 0f;
                    }
                    _hiddenDisclaimer.enabled = false;
                }
            }
            if (_hiddenDisclaimer != null)
            {
                if (_hiddenDisclaimerCanvas != null &&
                    _hiddenDisclaimerCanvas.alpha != 0f)
                    _hiddenDisclaimerCanvas.alpha = 0f;
                if (_hiddenDisclaimer.enabled) _hiddenDisclaimer.enabled = false;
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
            if (_isOpen) SetUnderlyingMenuVisible(false);
        }

        // 界面文字是在 Build 的时候写死的；游戏里从设置切换语言后，这里重建一次面板。
        private string _locSeen;

        private void CheckLanguageChanged()
        {
            string cur = Loc.CurrentLanguage;
            if (_locSeen == null) { _locSeen = cur; return; }
            if (cur == _locSeen) return;
            _locSeen = cur;
            RebuildUiForLanguage();
        }

        /// <summary>游戏语言变了 → 重建整个面板（保留房间/成员/聊天等状态字段）。</summary>
        private void RebuildUiForLanguage()
        {
            bool wasOpen = _isOpen;
            Plugin.Log.LogInfo("BZM: 游戏语言变了 → " + Loc.CurrentLanguage + "，重建界面文字");
            try
            {
                if (_panel != null) Destroy(_panel);
                if (_toastGo != null) Destroy(_toastGo);
                _panel = null;
                _toastGo = null;

                BuildPanel();
                SetOpen(false);
                if (wasOpen) SetOpen(true);
                _roomPageDirty = true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 重建界面失败: " + e.Message);
            }
        }

        private void Update()
        {
            if (_returningToMenu && Player.main == null && !WaitScreen.IsWaiting)
                _returningToMenu = false;
#if BZM_E2E
            if (_pendingUploadSlot != null && Player.main != null && !WaitScreen.IsWaiting)
            {
                string upSlot = _pendingUploadSlot;
                _pendingUploadSlot = null;
                StartUpload(upSlot);
            }
#endif

            CheckLanguageChanged();
#if BZM_E2E
            TickSave();
#endif
            TickWorldUi();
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
                _status.text = (on ? Loc.T("已连接", "Connected") : Loc.T("未连接", "Disconnected")) + "  ·  " + who;
            }
        }

        // ================= 跟服务器打交道 =================

        private void RequestRoomList(string search, bool forMyRooms = false)
        {
            _listForMyRooms = forMyRooms;
            _rooms.Clear();
            ClearRoomListUi();
            if (forMyRooms) ClearMyRoomLists();

            if (Sender == null)
            {
                return;
            }

            // Empty normal query lists public rooms; non-empty searches by
            // exact UID. "mine" is the separate management view and includes
            // offline/unready rooms owned or previously joined by this player.
            if (forMyRooms)
                Sender("WORLD_LIST", new[] { "", "mine" });
            else
                Sender("WORLD_LIST", new[] { (search ?? "").Trim() });
        }

        private void DoCreateRoom()
        {
            if (!_saveSlotChosen)
            {
                _hint.text = Loc.T("请先选择存档（新游戏 或 一个已有存档）", "Pick a save first (New Game or an existing save)");
                ShowPage(_savePickPage);
                return;
            }

            string name = _createNameInput != null ? _createNameInput.text.Trim() : "";
            if (string.IsNullOrEmpty(name))
            {
                name = Loc.T("联机房间", "Co-op room");
            }

            if (Sender == null)
            {
                return;
            }

            _hint.text = Loc.T("正在创建…", "Creating…");
            _lastCreatedWorldID = null;
            _pendingCreatedWorldName = name;
            _pendingCreatedWorldMax = _createMax;
            _pendingCreatedWorldJoinMode = _createApply ? "apply" : "open";
            _pendingCreatedWorldPublic = _createPublic;
            _pendingWorldImportSlot = !string.IsNullOrEmpty(_saveSlot) ? _saveSlot : null;
            _pendingWorldImportID = null;
#if BZM_E2E
            _worldPreparedForTest = false;
#endif
            Sender("WORLD_CREATE", new[]
            {
                name,
                _createMax.ToString(),
                _createApply ? "apply" : "open",
                _createPublic ? "1" : "0",
            });
        }

        /// <summary>服务器发来的消息（主线程调用）。</summary>
        public void OnServerMessage(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "INWORLD":
                {
                    int pid = msg.IntArg(0);
                    string name = msg.Arg(1);
                    if (pid > 0 && !string.IsNullOrEmpty(name))
                    {
                        _members[pid] = name;
                    }
                    // 房主也发 INWORLD（他读档可能比我们晚）→ 别弹“房主 加入了房间”，会看不懂
                    if (pid != MyId && pid != _roomHostId)
                    {
                        Toast(name + Loc.T(" 加入了房间", " joined the room"));
                    }
                    break;
                }

                case "WORLD_CREATED":
                case "WORLD_ITEM":
                case "WORLD_LIST_END":
                case "WORLD_OPENED":
                case "WORLD_COORDINATOR":
                case "WORLD_JOIN_PENDING":
                case "WORLD_JOIN_ACCEPTED":
                case "WORLD_JOIN_REJECTED":
                case "WORLD_APPLICANT":
                case "WORLD_APPLICANT_DECIDED":
                case "WORLD_DOWNLOAD_FILE":
                case "WORLD_DOWNLOAD_READY":
                case "WORLD_ICON":
                case "WORLD_CLOSED":
                case "WORLD_LEFT":
                case "WORLD_DELETED":
                case "WORLD_RESTORED":
                case "WORLD_IMPORT_READY":
                case "WORLD_IMPORT_DONE":
                case "WORLD_RESTORE_BEGIN":
                case "WORLD_RESTORE_BASE_DELTA":
                case "WORLD_RESTORE_ENTITY":
                case "WORLD_RESTORE_PLAYER_STATE":
                case "WORLD_RESTORE_END":
                case "WORLD_MEMBER":
                case "WORLD_MEMBERS_END":
                case "WORLD_MEMBER_UPDATED":
                case "WORLD_ERROR":
                    OnWorldServerMessage(msg);
                    break;

                case "ERROR":
                    _hint.text = Loc.ServerError(msg);
                    if (IsInWorldSession)
                    {
                        RequestRoomMembers(RoomId);
                    }
                    else if (InRoom)
                    {
                        RequestRoomInfo();
                    }
                    break;

                default:
                    OnRoomMessage(msg);   // 其余（房间/聊天/成员/申请…)交给 LobbyUI.Room.cs
                    break;
            }
        }

        public void ShowProtocolRejected(NetMessage msg)
        {
            string code = msg.Arg(0);
            string client = msg.Arg(1);
            string server = msg.Arg(2);
            string text = code == "version_required"
                ? Loc.T(
                    "服务器要求新版协议，但客户端没有发送版本。请更新客户端。",
                    "The server requires a protocol version, but this client did not send one. Update the client.")
                : Loc.T(
                    "协议版本不兼容：客户端 v" + client + "，服务器 v" + server
                        + "。请让两端使用同一版本。",
                    "Protocol mismatch: client v" + client + ", server v" + server
                        + ". Use the same version on both ends.");
            if (_hint != null) _hint.text = text;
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
                MakeText(_roomListRoot, Loc.T("没有找到房间", "No rooms found"), 20, TextAnchor.MiddleCenter,
                    Vector2.zero, new Vector2(800f, 40f));
                return;
            }

            foreach (RoomEntry r in _rooms)
            {
                RoomEntry captured = r;
                BuildRoomCard(captured);
            }
        }

        private void BuildRoomCard(RoomEntry room)
        {
            RoomEntry captured = room;
            Button button = MakeButton(_roomListRoot, "", Vector2.zero,
                new Vector2(860f, 48f), () => OnClickRoom(captured));
            Text placeholder = button.GetComponentInChildren<Text>(true);
            if (placeholder != null) placeholder.gameObject.SetActive(false);
            LayoutElement layout = button.gameObject.AddComponent<LayoutElement>();
            layout.preferredHeight = 48f;
            layout.minHeight = 48f;

            Text name = MakeText(button.transform, TruncateRoomName(room.Name), 20,
                TextAnchor.MiddleLeft, new Vector2(-170f, 0f), new Vector2(500f, 44f));
            name.color = UiStyle.Text;
            name.horizontalOverflow = HorizontalWrapMode.Wrap;
            name.verticalOverflow = VerticalWrapMode.Truncate;

            Text count = MakeText(button.transform, room.Count + "/" + room.Max, 17,
                TextAnchor.MiddleCenter, new Vector2(105f, 0f), new Vector2(70f, 30f));
            count.color = UiStyle.TextDim;

            Text joinMode = MakeText(button.transform,
                room.JoinMode == "apply" ? Loc.T("申请加入", "Apply") : Loc.T("直接加入", "Open"),
                16, TextAnchor.MiddleCenter, new Vector2(200f, 0f), new Vector2(100f, 30f));
            joinMode.color = UiStyle.TextDim;
            joinMode.resizeTextForBestFit = true;
            joinMode.resizeTextMinSize = 11;
            joinMode.resizeTextMaxSize = 16;

            bool pending = room.Access == "pending";
            Text state = MakeText(button.transform,
                pending ? Loc.T("等待批准", "Pending")
                    : room.Public ? Loc.T("公开", "Public") : Loc.T("不公开", "Private"),
                16, TextAnchor.MiddleCenter, new Vector2(320f, 0f), new Vector2(140f, 30f));
            state.color = pending ? UiStyle.Warn : UiStyle.TextDim;
        }

        private static string TruncateRoomName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= 36) return name;
            return name.Substring(0, 35).TrimEnd() + "…";
        }

        private void OnClickRoom(RoomEntry r)
        {
            ShowRoomDetail(r);
        }

        // ---------------- 房间详情页（仿官方存档信息卡片） ----------------

        private static Image MakeBox(Transform parent, Vector2 pos, Vector2 size, Color color)
        {
            GameObject go = new GameObject("Box");
            go.transform.SetParent(parent, false);
            Image img = go.AddComponent<Image>();
            img.sprite = UiStyle.Rounded;
            img.type = Image.Type.Sliced;
            img.color = color;
            img.raycastTarget = false;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return img;
        }

        private void ShowRoomDetail(RoomEntry r)
        {
            _detailReturnPage = _myRoomsPage != null && _myRoomsPage.activeSelf
                ? _myRoomsPage : _lobbyPage;
            _detailRoom = r;
            _detailMemberEntries.Clear();

            _detailName.text = r.Name;
            string host = !string.IsNullOrEmpty(r.CreatorName)
                ? r.CreatorName
                : (!string.IsNullOrEmpty(r.CreatorIdentity)
                    ? FriendlyIdentity(r.CreatorIdentity)
                    : Loc.T("未知", "Unknown"));
            _detailSub.text = Loc.T("房主 ", "Host ") + host
                + "   ·   " + Loc.T("房间 ID ", "Room ID ") + r.Id;
            _detailTags.text = (r.Public ? Loc.T("公开", "Public") : Loc.T("不公开", "Private"))
                + "   ·   " + (r.JoinMode == "apply" ? Loc.T("申请加入", "Apply") : Loc.T("直接加入", "Open"))
                + "   ·   " + r.Status;
            if (!string.IsNullOrEmpty(r.SaveSummary))
            {
                _detailSaveName.text = r.SaveSummary;
            }
            else if (r.BaseFiles > 0)
                _detailSaveName.text = Loc.T("存档已上传", "Save uploaded");
            else if (r.Status == "CREATING")
                _detailSaveName.text = Loc.T("等待上传存档", "Waiting for save upload");
            else
                _detailSaveName.text = Loc.T("没有可用的存档信息", "No save details");
            if (r.BaseFiles > 0)
                _detailSaveMeta.text = string.Format(
                    Loc.T("已上传  ·  {0:0.0} MB  ·  {1} 个文件", "Uploaded  ·  {0:0.0} MB  ·  {1} files"),
                    r.BaseBytes / 1048576.0, r.BaseFiles);
            else if (r.Status == "CREATING")
                _detailSaveMeta.text = Loc.T("等待上传基础存档", "Waiting for base save");
            else
                _detailSaveMeta.text = Loc.T("基础存档信息不可用", "Base save metadata unavailable");

            SetDetailDefaultThumbnail();
            RebuildDetailIcons(r.SaveIcons);

            _detailPlayersLabel.text = Loc.T("玩家 ", "Players ") + r.Count + "/" + r.Max;
            _detailMembers.gameObject.SetActive(true);
            _detailMembers.text = Loc.T("正在读取成员…", "Loading members…");
            ClearDetailMemberRows();

            ShowPage(_detailPage);
            _title.text = Loc.T("房间详情", "Room details") + " · " + r.Name;
            if (Sender != null
#if BZM_E2E
                && !_previewDetail
#endif
            )
                Sender("WORLD_MEMBERS_REQ", new[] { r.Id });
#if BZM_E2E
            if (Sender != null && !_previewDetail)
#else
            if (Sender != null)
#endif
                Sender("WORLD_ICON_REQ", new[] { r.Id });
        }

        private void SetDetailDefaultThumbnail()
        {
            _detailShot.texture = null;
            Texture2D def = Plugin.GetNewGameThumbnail();
            if (def != null) _detailShot.texture = def;
            _detailGlyph.gameObject.SetActive(_detailShot.texture == null);
        }

        private void RebuildDetailIcons(string iconsCsv)
        {
            if (_detailIconsRoot == null) return;
            for (int i = _detailIconsRoot.transform.childCount - 1; i >= 0; i--)
                DestroyImmediate(_detailIconsRoot.transform.GetChild(i).gameObject);
            if (string.IsNullOrEmpty(iconsCsv)) return;

            string[] keys = iconsCsv.Split(',');
            float x = 0f;
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i].Trim();
                if (key.Length == 0) continue;
                Sprite sp = SaveIcons.Get(key);
                if (sp == null) continue;
                GameObject ic = new GameObject("Icon_" + key);
                ic.transform.SetParent(_detailIconsRoot.transform, false);
                Image im = ic.AddComponent<Image>();
                im.sprite = sp;
                im.raycastTarget = false;
                im.preserveAspect = true;
                RectTransform rt = ic.GetComponent<RectTransform>();
                rt.anchorMin = rt.anchorMax = new Vector2(0f, 0.5f);
                rt.pivot = new Vector2(0f, 0.5f);
                rt.anchoredPosition = new Vector2(x, 0f);
                rt.sizeDelta = new Vector2(26f, 26f);
                x += 30f;
            }
        }

        private void ClearDetailMemberRows()
        {
            if (_detailMemberRoot == null) return;
            for (int i = _detailMemberRoot.childCount - 1; i >= 0; i--)
                DestroyImmediate(_detailMemberRoot.GetChild(i).gameObject);
        }

        private void RebuildDetailMemberRows()
        {
            if (_detailMemberRoot == null || _detailMembers == null) return;
            ClearDetailMemberRows();
            if (_detailMemberEntries.Count == 0)
            {
                _detailMembers.gameObject.SetActive(true);
                _detailMembers.text = Loc.T("暂无成员", "No members");
                return;
            }
            _detailMembers.gameObject.SetActive(false);
            _detailMemberEntries.Sort((a, b) =>
            {
                bool aHost = a.Role == "creator";
                bool bHost = b.Role == "creator";
                if (aHost != bHost) return aHost ? -1 : 1;
                return string.CompareOrdinal(a.Name, b.Name);
            });

            int rows = Mathf.Min(4, _detailMemberEntries.Count);
            for (int i = 0; i < rows; i++)
            {
                DetailMemberEntry entry = _detailMemberEntries[i];
                GameObject row = new GameObject("MemberRow", typeof(RectTransform));
                row.transform.SetParent(_detailMemberRoot, false);
                RectTransform rt = row.GetComponent<RectTransform>();
                rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(0f, -i * 27f);
                rt.sizeDelta = new Vector2(396f, 26f);

                bool host = entry.Role == "creator";
                Text marker = MakeText(row.transform, host ? "★" : "●", 17,
                    TextAnchor.MiddleCenter, new Vector2(-186f, 0f), new Vector2(24f, 26f));
                marker.color = host ? UiStyle.Accent : UiStyle.TextDim;

                Text name = MakeText(row.transform, TruncateMemberName(entry.Name), 17,
                    TextAnchor.MiddleLeft, new Vector2(-42f, 0f), new Vector2(240f, 26f));
                name.color = UiStyle.Text;
                name.resizeTextForBestFit = true;
                name.resizeTextMinSize = 12;
                name.resizeTextMaxSize = 17;
                name.horizontalOverflow = HorizontalWrapMode.Wrap;
                name.verticalOverflow = VerticalWrapMode.Truncate;

                Text status = MakeText(row.transform, entry.Online
                        ? Loc.T("在线", "Online") : Loc.T("离线", "Offline"),
                    16, TextAnchor.MiddleCenter, new Vector2(145f, 0f), new Vector2(80f, 26f));
                status.color = entry.Online ? UiStyle.Success : UiStyle.TextDim;
            }
        }

        private static string TruncateMemberName(string name)
        {
            if (string.IsNullOrEmpty(name)) return Loc.T("玩家", "Player");
            if (name.Length <= 20) return name;
            return name.Substring(0, 19).TrimEnd() + "…";
        }

        private void OnWorldIcon(NetMessage msg)
        {
            if (_detailRoom == null || msg.Arg(0) != _detailRoom.Id) return;
            string b64 = msg.Arg(1);
            if (string.IsNullOrEmpty(b64) || b64 == "-")
            {
                SetDetailDefaultThumbnail();
                return;
            }
            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.LoadImage(bytes);
                _detailShot.texture = tex;
                _detailGlyph.gameObject.SetActive(false);
            }
            catch
            {
                SetDetailDefaultThumbnail();
            }
        }

        private void BuildDetailPage()
        {
            _detailPage = new GameObject("DetailPage");
            _detailPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _detailPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            // ---- 上半：缩略图方框 + 房间名 / 副标题 / 标签 ----
            MakeBox(_detailPage.transform, new Vector2(-340f, 135f), new Vector2(150f, 112f),
                new Color(0.05f, 0.2f, 0.24f, 0.95f));

            // 存档截图（官方存档卡片一样的缩略图；新游戏 → 官方宣传图）
            GameObject shotGo = new GameObject("Shot");
            shotGo.transform.SetParent(_detailPage.transform, false);
            _detailShot = shotGo.AddComponent<RawImage>();
            _detailShot.raycastTarget = false;
            RectTransform srt = shotGo.GetComponent<RectTransform>();
            srt.anchorMin = srt.anchorMax = new Vector2(0.5f, 0.5f);
            srt.pivot = new Vector2(0.5f, 0.5f);
            srt.anchoredPosition = new Vector2(-340f, 135f);
            srt.sizeDelta = new Vector2(150f, 112f);

            _detailGlyph = MakeText(_detailPage.transform, "◈", 44, TextAnchor.MiddleCenter,
                new Vector2(-340f, 135f), new Vector2(150f, 112f));
            _detailGlyph.color = new Color(0.23f, 0.48f, 0.51f, 1f);

            _detailName = MakeText(_detailPage.transform, "", 34, TextAnchor.MiddleLeft,
                new Vector2(-45f, 165f), new Vector2(420f, 44f));
            _detailName.color = UiStyle.Text;

            _detailSub = MakeText(_detailPage.transform, "", 16, TextAnchor.MiddleLeft,
                new Vector2(-20f, 126f), new Vector2(470f, 24f));
            _detailSub.color = UiStyle.TextDim;

            _detailTags = MakeText(_detailPage.transform, "", 15, TextAnchor.MiddleLeft,
                new Vector2(-20f, 98f), new Vector2(470f, 22f));
            _detailTags.color = UiStyle.Accent;

            MakeLine(_detailPage.transform, new Vector2(0f, 76f), new Vector2(900f, 1.5f), UiStyle.Border);

            // ---- 左卡片：存档 ----
            MakeBox(_detailPage.transform, new Vector2(-240f, -25f), new Vector2(470f, 180f),
                new Color(0.055f, 0.165f, 0.196f, 0.9f));
            MakeBox(_detailPage.transform, new Vector2(-460f, 48f), new Vector2(4f, 20f),
                UiStyle.Accent);
            Text saveLabel = MakeText(_detailPage.transform, Loc.T("存档", "SAVE"), 15, TextAnchor.MiddleLeft,
                new Vector2(-372f, 48f), new Vector2(160f, 22f));
            saveLabel.color = UiStyle.Accent;
            MakeLine(_detailPage.transform, new Vector2(-240f, 24f),
                new Vector2(430f, 1f), UiStyle.Border);

            // 描述可能很长（生存 · 17 小时 26 分钟 · 4 September 2026 · 3:48 PM）→ 要换行！
            _detailSaveName = MakeText(_detailPage.transform, "", 20, TextAnchor.UpperLeft,
                new Vector2(-255f, -10f), new Vector2(430f, 48f));
            _detailSaveName.horizontalOverflow = HorizontalWrapMode.Wrap;
            _detailSaveName.verticalOverflow = VerticalWrapMode.Overflow;
            _detailSaveName.color = UiStyle.Text;

            _detailSaveMeta = MakeText(_detailPage.transform, "", 14, TextAnchor.MiddleLeft,
                new Vector2(-255f, -58f), new Vector2(400f, 20f));
            _detailSaveMeta.color = UiStyle.TextDim;

            _detailIconsRoot = new GameObject("Icons");
            _detailIconsRoot.transform.SetParent(_detailPage.transform, false);
            RectTransform irt = _detailIconsRoot.AddComponent<RectTransform>();
            irt.anchorMin = irt.anchorMax = new Vector2(0.5f, 0.5f);
            irt.pivot = new Vector2(0.5f, 0.5f);
            irt.anchoredPosition = new Vector2(-235f, -90f);
            irt.sizeDelta = new Vector2(440f, 26f);

            // ---- 右卡片：玩家 ----
            MakeBox(_detailPage.transform, new Vector2(250f, -25f), new Vector2(440f, 180f),
                new Color(0.055f, 0.165f, 0.196f, 0.9f));
            MakeBox(_detailPage.transform, new Vector2(40f, 48f), new Vector2(4f, 20f),
                UiStyle.Accent);
            _detailPlayersLabel = MakeText(_detailPage.transform, "", 16, TextAnchor.MiddleLeft,
                new Vector2(172f, 48f), new Vector2(240f, 24f));
            _detailPlayersLabel.color = UiStyle.Accent;
            MakeLine(_detailPage.transform, new Vector2(250f, 25f),
                new Vector2(396f, 1f), UiStyle.Border);

            _detailMembers = MakeText(_detailPage.transform, "", 16, TextAnchor.MiddleLeft,
                new Vector2(250f, -46f), new Vector2(396f, 32f));
            _detailMembers.color = UiStyle.TextDim;

            GameObject memberRoot = new GameObject("MemberRows");
            memberRoot.transform.SetParent(_detailPage.transform, false);
            RectTransform mrt = memberRoot.AddComponent<RectTransform>();
            mrt.anchorMin = mrt.anchorMax = new Vector2(0.5f, 0.5f);
            mrt.pivot = new Vector2(0.5f, 0.5f);
            mrt.anchoredPosition = new Vector2(250f, -46f);
            mrt.sizeDelta = new Vector2(396f, 112f);
            _detailMemberRoot = memberRoot.transform;

            // ---- 底部按钮 ----
            MakeButton(_detailPage.transform, Loc.T("← 返回", "← Back"), new Vector2(-390f, -255f),
                new Vector2(130f, 44f), ReturnFromRoomDetail);

            MakeButton(_detailPage.transform, Loc.T("加入房间", "Join room"), new Vector2(330f, -250f),
                new Vector2(220f, 48f), OnClickJoinDetail, BtnKind.Primary);
        }

        private void OnClickJoinDetail()
        {
            if (_detailRoom == null || Sender == null) return;
            _hint.text = Loc.T("正在加入: ", "Joining: ") + _detailRoom.Name;
            Sender("WORLD_JOIN", new[] { _detailRoom.Id });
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
            t.color = UiStyle.Text;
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
            Vector2 size, Action onClick, BtnKind kind = BtnKind.Normal,
            TextAnchor align = TextAnchor.MiddleCenter)
        {
            GameObject go = new GameObject("Button");
            go.transform.SetParent(parent, false);

            Image img = go.AddComponent<Image>();
            img.sprite = UiStyle.Rounded;
            img.type = Image.Type.Sliced;
            img.color = kind == BtnKind.Primary ? UiStyle.Accent
                       : kind == BtnKind.Danger ? UiStyle.Danger
                       : UiStyle.Btn;

            Button b = go.AddComponent<Button>();
            b.targetGraphic = img;

            // 悬停/按下给点反馈（Button 会拿这里的颜色去乘 Image 的颜色）
            ColorBlock cb = b.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.4f, 1.4f, 1.4f, 1f);
            cb.pressedColor = new Color(0.72f, 0.72f, 0.72f, 1f);
            cb.selectedColor = Color.white;
            cb.disabledColor = new Color(0.5f, 0.5f, 0.5f, 0.5f);
            cb.fadeDuration = 0.08f;
            b.colors = cb;

            if (onClick != null)
            {
                b.onClick.AddListener(() => onClick());
            }

            Text t = MakeText(go.transform, label, 20, align, Vector2.zero, size);
            t.color = kind == BtnKind.Primary ? UiStyle.OnAccent : UiStyle.Text;

            // 有的语言比中文/英文长很多（比如荷兰语 Search = Zoekopdracht）→
            // 文字超出按钮边框。开 Best Fit：放不下就自动把字号缩小（最小 10）。
            t.resizeTextForBestFit = true;
            t.resizeTextMinSize = 10;
            t.resizeTextMaxSize = 20;

            RectTransform trt = t.GetComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            if (align == TextAnchor.MiddleCenter)
            {
                trt.offsetMin = Vector2.zero;
                trt.offsetMax = Vector2.zero;
            }
            else
            {
                trt.offsetMin = new Vector2(18f, 0f);
                trt.offsetMax = new Vector2(-18f, 0f);
            }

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
            bg.sprite = UiStyle.Rounded;
            bg.type = Image.Type.Sliced;
            bg.color = UiStyle.FieldBg;

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            AddOutline(go.transform);

            Text ph = MakeText(go.transform, placeholder, 18, TextAnchor.MiddleLeft, Vector2.zero, size);
            ph.color = UiStyle.TextDim;
            ph.resizeTextForBestFit = true;
            ph.resizeTextMinSize = 10;
            ph.resizeTextMaxSize = 18;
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
