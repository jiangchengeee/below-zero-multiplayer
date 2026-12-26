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
    /// Persistent server-world browser and creation flow. This uses the same
    /// UGUI panel/theme as the lobby instead of introducing a second UI stack.
    /// </summary>
    public partial class LobbyUI
    {
        private sealed class WorldEntry
        {
            public string Id, Name, Status;
            public string Role;
            public int Members, Max, IsCreator;
            public long LastPlayed;
            public ulong Revision, Checkpoint;
        }

        private sealed class WorldMemberEntry
        {
            public string Identity, Role;
            public bool Online;
        }

        private GameObject _worldHubPage;
        private GameObject _worldCreatePage;
        private GameObject _worldMembersPage;
        private Transform _worldListRoot;
        private Transform _worldMembersRoot;
        private Text _worldSummary;
        private Text _worldMembersSummary;
        private InputField _worldNameInput;
        private InputField _worldJoinInput;
        private Button _worldFreezeButton;
        private Text _worldCreateSummary;
        private readonly List<Button> _worldMaxButtons = new List<Button>();
        private readonly List<WorldEntry> _worlds = new List<WorldEntry>();
        private readonly List<WorldMemberEntry> _worldMembers = new List<WorldMemberEntry>();
        private string _worldMembersWorldID;
        private string _worldMembersWorldName;
        private string _worldMembersOwnRole;
        private bool _worldCreateFromLocal = true;
        private int _worldCreateMax = 4;
        private string _pendingWorldImportSlot;
        private string _pendingWorldImportID;
        private string _pendingNewGameWorldID;
        private string _adoptCurrentGameWorldID;
        private string _pendingWorldRestoreID;
        private ulong _worldRestoreRevision;
        private bool _worldResyncInFlight;
        private float _lastWorldResyncAt = -10f;
#if BZM_E2E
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
        private volatile bool _worldDownloading;
        private volatile int _worldDownloadReceived;
        private volatile string _worldDownloadError;
        private string _worldSessionId;
        private int _worldCoordinatorPid;
        private int _pendingWorldCoordinatorPid;
        private readonly List<string> _worldDownloadPaths = new List<string>();
        private readonly List<int> _worldDownloadSizes = new List<int>();

        public bool IsInWorldSession
        {
            get { return !string.IsNullOrEmpty(_worldSessionId); }
        }

        public bool IsWorldCoordinator(int playerId)
        {
            return IsInWorldSession && playerId != 0 && playerId == _worldCoordinatorPid;
        }

        /// <summary>
        /// The live host for either transport mode. Persistent worlds use the
        /// runtime coordinator selected by the server, not a traditional room
        /// creator, because the coordinator can change between sessions.
        /// </summary>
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
            if (Sender == null || string.IsNullOrEmpty(name)
                || string.IsNullOrEmpty(slot)) return false;
            return CreateWorldForTestInternal(name, maxPlayers, slot);
        }

        public bool CreateNewGameWorldForTest(string name, int maxPlayers)
        {
            if (Sender == null || string.IsNullOrEmpty(name)) return false;
            return CreateWorldForTestInternal(name, maxPlayers, null);
        }

        private bool CreateWorldForTestInternal(
            string name, int maxPlayers, string slot)
        {
            _lastCreatedWorldID = null;
            _worldPreparedForTest = false;
            _pendingWorldImportSlot = slot;
            _pendingWorldImportID = null;
            Sender("WORLD_CREATE", new[] { name, maxPlayers.ToString() });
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
            return FreezeWorldSession();
        }

        /// <summary>Test/UI-preview hook. Normal hotkey behavior is unchanged.</summary>
        public bool OpenWorldPageForPreview(bool createPage)
        {
            if (_panel == null) return false;
            SetOpen(true);
            if (createPage)
            {
                ShowPage(_worldCreatePage);
            }
            else
            {
                ShowPage(_worldHubPage);
                RequestWorldList();
            }
            return true;
        }
#endif

        private void BuildWorldPages()
        {
            BuildWorldHubPage();
            BuildWorldCreatePage();
            BuildWorldMembersPage();
        }

        private void BuildWorldHubPage()
        {
            _worldHubPage = NewPage("WorldHubPage");
            MakeButton(_worldHubPage.transform, Loc.T("← 返回大厅", "← Back to lobby"),
                new Vector2(-392f, 208f), new Vector2(150f, 42f), () => ShowPage(_lobbyPage));
            MakeButton(_worldHubPage.transform, Loc.T("刷新", "Refresh"),
                new Vector2(205f, 208f), new Vector2(110f, 42f), RequestWorldList);
            _worldFreezeButton = MakeButton(_worldHubPage.transform,
                Loc.T("冻结世界", "Freeze world"),
                new Vector2(-90f, 208f), new Vector2(150f, 42f),
                () => { FreezeWorldSession(); },
                BtnKind.Danger);
            MakeButton(_worldHubPage.transform, Loc.T("＋ 创建世界", "＋ Create world"),
                new Vector2(365f, 208f), new Vector2(170f, 42f), () => ShowPage(_worldCreatePage),
                BtnKind.Primary);

            Text kicker = MakeText(_worldHubPage.transform, Loc.T("服务器持久世界", "PERSISTENT SERVER WORLDS"),
                14, TextAnchor.MiddleLeft, new Vector2(-330f, 164f), new Vector2(300f, 24f));
            kicker.color = UiStyle.Accent;
            _worldSummary = MakeText(_worldHubPage.transform, Loc.T("正在读取世界…", "Loading worlds…"),
                17, TextAnchor.MiddleLeft, new Vector2(70f, 164f), new Vector2(610f, 26f));
            _worldSummary.color = UiStyle.TextDim;

            _worldJoinInput = MakeInput(_worldHubPage.transform,
                Loc.T("输入世界 ID 加入…", "Join by world ID…"),
                new Vector2(-90f, 121f), new Vector2(500f, 36f));
            MakeButton(_worldHubPage.transform, Loc.T("加入", "Join"),
                new Vector2(250f, 121f), new Vector2(130f, 36f), JoinWorldFromInput);

            GameObject scrollGo = NewStretch("WorldScroll", _worldHubPage.transform,
                new Vector2(50f, 48f), new Vector2(-50f, -142f));
            ScrollRect scroll = scrollGo.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 28f;

            GameObject viewport = NewStretch("Viewport", scrollGo.transform, Vector2.zero, Vector2.zero);
            viewport.AddComponent<Image>().color = new Color(0, 0, 0, 0.001f);
            viewport.AddComponent<Mask>().showMaskGraphic = false;
            scroll.viewport = viewport.GetComponent<RectTransform>();

            GameObject content = new GameObject("Content");
            content.transform.SetParent(viewport.transform, false);
            RectTransform crt = content.AddComponent<RectTransform>();
            crt.anchorMin = new Vector2(0f, 1f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0.5f, 1f);
            crt.anchoredPosition = Vector2.zero;
            crt.sizeDelta = new Vector2(0f, 0f);
            VerticalLayoutGroup layout = content.AddComponent<VerticalLayoutGroup>();
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            layout.spacing = 14f;
            ContentSizeFitter fitter = content.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.content = crt;
            _worldListRoot = content.transform;
        }

        private void BuildWorldCreatePage()
        {
            _worldCreatePage = NewPage("WorldCreatePage");
            MakeButton(_worldCreatePage.transform, Loc.T("← 返回", "← Back"),
                new Vector2(-392f, 208f), new Vector2(130f, 42f), () => ShowPage(_worldHubPage));

            Text heading = MakeText(_worldCreatePage.transform, Loc.T("创建新的联机世界", "Create a new online world"),
                28, TextAnchor.MiddleLeft, new Vector2(-190f, 166f), new Vector2(560f, 42f));
            heading.color = UiStyle.Text;

            Image card = MakeBox(_worldCreatePage.transform, new Vector2(0f, -20f),
                new Vector2(840f, 340f), UiStyle.Surface);
            AddOutline(card.transform);

            Text label = MakeText(card.transform, Loc.T("世界名称", "WORLD NAME"), 14,
                TextAnchor.MiddleLeft, new Vector2(-300f, 120f), new Vector2(200f, 24f));
            label.color = UiStyle.TextDim;
            _worldNameInput = MakeInput(card.transform, Loc.T("给这个世界起个名字…", "Name this world…"),
                new Vector2(-80f, 74f), new Vector2(440f, 46f));

            Text maxLabel = MakeText(card.transform, Loc.T("人数上限", "PLAYER LIMIT"), 14,
                TextAnchor.MiddleLeft, new Vector2(-300f, 16f), new Vector2(180f, 24f));
            maxLabel.color = UiStyle.TextDim;
            _worldMaxButtons.Clear();
            for (int i = 0; i < 3; i++)
            {
                int count = i + 2;
                Button button = MakeButton(card.transform, count + Loc.T(" 人", " players"),
                    new Vector2(-245f + i * 116f, -30f), new Vector2(102f, 42f),
                    () => { _worldCreateMax = count; RefreshWorldCreateSummary(); });
                _worldMaxButtons.Add(button);
            }

            Text sourceLabel = MakeText(card.transform, Loc.T("初始世界", "START FROM"), 14,
                TextAnchor.MiddleLeft, new Vector2(-300f, -84f), new Vector2(200f, 24f));
            sourceLabel.color = UiStyle.TextDim;
            MakeButton(card.transform, Loc.T("从本地存档导入", "Import local save"),
                new Vector2(-215f, -126f), new Vector2(220f, 44f),
                () => { _worldCreateFromLocal = true; _savePickForWorld = true; ShowPage(_savePickPage); });
            MakeButton(card.transform, Loc.T("新游戏", "New game"),
                new Vector2(25f, -126f), new Vector2(180f, 44f),
                () => { _worldCreateFromLocal = false; RefreshWorldCreateSummary(); });

            _worldCreateSummary = MakeText(_worldCreatePage.transform, "", 16, TextAnchor.MiddleCenter,
                new Vector2(0f, -224f), new Vector2(820f, 28f));
            _worldCreateSummary.color = UiStyle.TextDim;
            MakeButton(_worldCreatePage.transform, Loc.T("创建世界", "Create world"),
                new Vector2(0f, -260f), new Vector2(260f, 50f), SubmitWorldCreate, BtnKind.Primary);
            RefreshWorldCreateSummary();
        }

        private void RefreshWorldCreateSummary()
        {
            for (int i = 0; i < _worldMaxButtons.Count; i++)
                SetButtonActive(_worldMaxButtons[i], i + 2 == _worldCreateMax);
            if (_worldCreateSummary == null) return;
            string source = _worldCreateFromLocal
                ? (string.IsNullOrEmpty(_saveSlot) ? Loc.T("请选择本地存档", "Choose a local save")
                    : Loc.T("导入 ", "Import ") + SaveFiles.Friendly(_saveSlot))
                : Loc.T("创建新游戏，完成初始保存后上传", "Create a new game and upload its first save");
            _worldCreateSummary.text = string.Format(Loc.T("{0} 人  ·  {1}", "{0} players  ·  {1}"),
                _worldCreateMax, source);
        }

        private void SubmitWorldCreate()
        {
            string name = _worldNameInput != null ? _worldNameInput.text.Trim() : "";
            if (string.IsNullOrEmpty(name))
            {
                _hint.text = Loc.T("请先填写世界名称", "Enter a world name");
                return;
            }
            if (_worldCreateFromLocal && string.IsNullOrEmpty(_saveSlot))
            {
                _hint.text = Loc.T("请先选择本地存档", "Choose a local save first");
                ShowPage(_savePickPage);
                return;
            }
            _pendingWorldImportSlot = _worldCreateFromLocal ? _saveSlot : null;
            _hint.text = Loc.T("正在创建世界…", "Creating world…");
            if (Sender != null)
                Sender("WORLD_CREATE", new[] { name, _worldCreateMax.ToString() });
        }

        private void RequestWorldList()
        {
            _worlds.Clear();
            RebuildWorldList();
            if (_worldSummary != null) _worldSummary.text = Loc.T("正在读取世界…", "Loading worlds…");
            if (Sender != null) Sender("WORLD_LIST", new string[0]);
        }

        private void OnWorldServerMessage(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "WORLD_CREATED":
                    _pendingWorldImportID = msg.Arg(0);
                    _lastCreatedWorldID = msg.Arg(0);
#if BZM_E2E
                    _worldPreparedForTest = false;
#endif
                    if (!string.IsNullOrEmpty(_pendingWorldImportSlot))
                    {
                        StartWorldUpload(_pendingWorldImportSlot);
                    }
                    else
                    {
                        StartNewGameWorld(msg.Arg(0));
                    }
                    break;
                case "WORLD_ITEM":
                    _worlds.Add(new WorldEntry
                    {
                        Id = msg.Arg(0), Name = msg.Arg(1), Status = msg.Arg(2),
                        Members = msg.IntArg(3), Max = msg.IntArg(4), IsCreator = msg.IntArg(5),
                        LastPlayed = ParseLong(msg.Arg(6)), Revision = ParseULong(msg.Arg(7)),
                        Checkpoint = ParseULong(msg.Arg(8)),
                        Role = !string.IsNullOrEmpty(msg.Arg(9)) ? msg.Arg(9)
                            : (msg.IntArg(5) != 0 ? "creator" : "member"),
                    });
                    break;
                case "WORLD_LIST_END":
                    RebuildWorldList();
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
                    if (_adoptCurrentGameWorldID == msg.Arg(0))
                    {
                        _adoptCurrentGameWorldID = null;
                        _pendingWorldCoordinatorPid = msg.IntArg(4);
                        _worldSessionId = msg.Arg(0);
                        _worldCoordinatorPid = _pendingWorldCoordinatorPid;
                        _pendingWorldRestoreID = msg.Arg(0);
                        Plugin.ResetWorldAnnounce();
                        _hint.text = Loc.T("联机世界已上线", "Online world is live");
                        RequestWorldList();
                        break;
                    }
                    _worldDownloadID = msg.Arg(0);
                    _pendingWorldCoordinatorPid = msg.IntArg(4);
                    Plugin.ResetWorldAnnounce();
                    _worldDownloadPaths.Clear();
                    _worldDownloadSizes.Clear();
                    _worldDownloadReceived = 0;
                    _worldDownloadError = null;
                    _hint.text = Loc.T("正在准备世界存档…", "Preparing world save…");
                    if (Sender != null) Sender("WORLD_DOWNLOAD_REQ", new[] { _worldDownloadID });
                    RequestWorldList();
                    break;
                case "WORLD_COORDINATOR":
                    if (msg.Arg(0) == _worldSessionId)
                    {
                        _worldCoordinatorPid = msg.IntArg(1);
                        _hint.text = Loc.T("世界协调者已切换", "World coordinator changed");
                        Plugin.Log.LogInfo("BZM: 世界协调者 → pid=" + _worldCoordinatorPid
                            + " identity=" + msg.Arg(2)
                            + " epoch=" + msg.Arg(3));
                        Plugin.OnWorldCoordinatorChanged(msg.Arg(0), _worldCoordinatorPid);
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
                case "WORLD_DELETED":
                    _hint.text = Loc.T("世界已移入删除保留区", "World moved to deletion retention");
                    RequestWorldList();
                    break;
                case "WORLD_RESTORED":
                    _hint.text = Loc.T("世界已恢复", "World restored");
                    RequestWorldList();
                    break;
                case "WORLD_CLOSED":
                    ClearWorldSession();
                    _hint.text = Loc.T("世界已冻结，可随时继续", "World frozen and ready to resume");
                    RequestWorldList();
                    ShowPage(_worldHubPage);
                    break;
                case "WORLD_RESTORE_BEGIN":
                    if (msg.Arg(0) == _worldSessionId)
                    {
                        _hint.text = Loc.T("正在恢复世界变化…", "Restoring world changes…");
                        Plugin.Log.LogInfo("BZM: 世界 delta 恢复开始 revision="
                            + msg.Arg(1) + " entities=" + msg.Arg(2));
                    }
                    break;
                case "WORLD_RESTORE_END":
                    if (msg.Arg(0) == _worldSessionId)
                    {
                        _worldRestoreRevision = ParseULong(msg.Arg(1));
                        _hint.text = Loc.T("世界变化已同步", "World changes synchronized");
                        _worldResyncInFlight = false;
#if BZM_E2E
                        _worldResyncCompletedForTest++;
#endif
                        Plugin.MarkWorldRestoreComplete(msg.Arg(0));
                        Plugin.Log.LogInfo("BZM: 世界 delta 恢复完成 revision="
                            + _worldRestoreRevision);
                    }
                    break;
                case "WORLD_MEMBER":
                    if (msg.Arg(0) == _worldMembersWorldID)
                    {
                        _worldMembers.Add(new WorldMemberEntry
                        {
                            Identity = msg.Arg(1),
                            Role = msg.Arg(2),
                            Online = msg.IntArg(3) != 0,
                        });
                    }
                    break;
                case "WORLD_MEMBERS_END":
                    if (msg.Arg(0) == _worldMembersWorldID)
                        RebuildWorldMembers();
                    break;
                case "WORLD_MEMBER_UPDATED":
                    OnWorldMemberUpdated(msg);
                    break;
                case "WORLD_ERROR":
                    if (msg.Arg(0) == "open") _adoptCurrentGameWorldID = null;
                    if (msg.Arg(0) == "import") CancelNewGameUpload();
                    if (msg.Arg(0) == "restore") ClearWorldSession();
                    _hint.text = WorldErrorText(msg.Arg(1));
                    break;
            }
        }

        private void RebuildWorldList()
        {
            if (_worldListRoot == null) return;
            if (_worldFreezeButton != null)
                _worldFreezeButton.gameObject.SetActive(IsWorldCoordinator(MyId));
            for (int i = _worldListRoot.childCount - 1; i >= 0; i--)
                DestroyImmediate(_worldListRoot.GetChild(i).gameObject);
            if (_worldSummary != null)
                _worldSummary.text = string.Format(Loc.T("{0} 个世界 · 离线时冻结", "{0} worlds · frozen while offline"), _worlds.Count);
            if (_worlds.Count == 0)
            {
                BuildWorldEmptyState();
                return;
            }
            for (int i = 0; i < _worlds.Count; i++) BuildWorldCard(_worlds[i]);
        }

        private void BuildWorldEmptyState()
        {
            GameObject card = new GameObject("Empty", typeof(RectTransform));
            card.transform.SetParent(_worldListRoot, false);
            LayoutElement le = card.AddComponent<LayoutElement>();
            le.preferredHeight = 220f;
            Text glyph = MakeText(card.transform, "◇", 42, TextAnchor.MiddleCenter,
                new Vector2(0f, 28f), new Vector2(120f, 58f));
            glyph.color = UiStyle.Accent;
            Text text = MakeText(card.transform, Loc.T("还没有联机世界", "No online worlds yet"),
                22, TextAnchor.MiddleCenter, new Vector2(0f, -28f), new Vector2(600f, 34f));
            Text sub = MakeText(card.transform, Loc.T("创建新世界，或在另一台设备上导入存档",
                "Create a new world or import a save from another device"),
                16, TextAnchor.MiddleCenter, new Vector2(0f, -64f), new Vector2(700f, 28f));
            sub.color = UiStyle.TextDim;
        }

        private void BuildWorldCard(WorldEntry world)
        {
            GameObject card = new GameObject("WorldCard", typeof(RectTransform));
            card.transform.SetParent(_worldListRoot, false);
            Image bg = card.AddComponent<Image>();
            bg.sprite = UiStyle.Rounded;
            bg.type = Image.Type.Sliced;
            bg.color = UiStyle.Surface;
            AddOutline(card.transform);
            LayoutElement le = card.AddComponent<LayoutElement>();
            le.preferredHeight = 118f;
            le.minHeight = 118f;

            Image stripe = MakeBox(card.transform, new Vector2(-396f, 0f), new Vector2(5f, 94f),
                StatusColor(world.Status));
            stripe.color = StatusColor(world.Status);

            Text name = MakeText(card.transform, world.Name, 22, TextAnchor.MiddleLeft,
                new Vector2(-170f, 24f), new Vector2(400f, 32f));
            name.horizontalOverflow = HorizontalWrapMode.Wrap;
            name.verticalOverflow = VerticalWrapMode.Truncate;
            Text meta = MakeText(card.transform, string.Format("{0}  ·  {1}/{2}  ·  {3}",
                world.Status, world.Members, world.Max, PlayedText(world.LastPlayed)),
                14, TextAnchor.MiddleLeft, new Vector2(-170f, -18f), new Vector2(400f, 24f));
            meta.color = UiStyle.TextDim;
            Text id = MakeText(card.transform, world.Id, 13, TextAnchor.MiddleLeft,
                new Vector2(-30f, -42f), new Vector2(280f, 20f));
            id.color = UiStyle.TextDim;
            id.horizontalOverflow = HorizontalWrapMode.Wrap;
            id.verticalOverflow = VerticalWrapMode.Truncate;

            if (world.IsCreator != 0)
            {
                Text owner = MakeText(card.transform, Loc.T("由我创建", "OWNED BY ME"), 12,
                    TextAnchor.MiddleCenter, new Vector2(-338f, -43f), new Vector2(100f, 20f));
                owner.color = UiStyle.Accent;
            }

            if (world.Role == "creator" || world.Role == "admin")
            {
                WorldEntry captured = world;
                MakeButton(card.transform, Loc.T("成员", "Members"),
                    new Vector2(142f, 32f), new Vector2(92f, 30f),
                    () => OpenWorldMembers(captured), BtnKind.Normal);
            }

            if (world.Status == "READY" || world.Status == "OFFLINE" || world.Status == "ACTIVE")
            {
                WorldEntry captured = world;
                string action = world.Status == "OFFLINE"
                    ? Loc.T("继续", "Resume")
                    : world.Status == "ACTIVE" ? Loc.T("加入", "Join") : Loc.T("打开", "Open");
                MakeButton(card.transform, action,
                    new Vector2(250f, -20f), new Vector2(120f, 40f),
                    () => { if (Sender != null) Sender("WORLD_OPEN", new[] { captured.Id }); },
                    BtnKind.Primary);
            }
            if (world.IsCreator != 0 && world.Status != "ACTIVE" && world.Status != "DELETED")
            {
                WorldEntry captured = world;
                MakeButton(card.transform, "✕", new Vector2(340f, 32f), new Vector2(34f, 30f),
                    () => { if (Sender != null) Sender("WORLD_DELETE", new[] { captured.Id }); },
                    BtnKind.Danger);
            }
        }

        private void JoinWorldFromInput()
        {
            string worldID = _worldJoinInput != null ? _worldJoinInput.text.Trim() : "";
            if (string.IsNullOrEmpty(worldID))
            {
                _hint.text = Loc.T("请输入世界 ID", "Enter a world ID");
                return;
            }
            _hint.text = Loc.T("正在加入世界…", "Joining world…");
            if (Sender != null) Sender("WORLD_JOIN", new[] { worldID });
        }

        private bool FreezeWorldSession()
        {
            if (!IsWorldCoordinator(MyId) || string.IsNullOrEmpty(_worldSessionId))
                return false;
            _hint.text = Loc.T("正在冻结世界…", "Freezing world…");
            if (Sender != null) Sender("WORLD_CLOSE", new[] { _worldSessionId });
            return true;
        }

        private void ClearWorldSession()
        {
            _worldSessionId = null;
            _worldCoordinatorPid = 0;
            _pendingWorldCoordinatorPid = 0;
            _worldReadySlot = null;
            _pendingWorldRestoreID = null;
            _worldRestoreRevision = 0;
            _worldResyncInFlight = false;
            Plugin.ResetWorldAnnounce();
        }

#if BZM_E2E
        internal int WorldResyncRequestedForTest
        {
            get { return _worldResyncRequestedForTest; }
        }

        internal int WorldResyncSentForTest
        {
            get { return _worldResyncSentForTest; }
        }

        internal int WorldResyncCompletedForTest
        {
            get { return _worldResyncCompletedForTest; }
        }

        internal int WorldResyncSuppressedForTest
        {
            get { return _worldResyncSuppressedForTest; }
        }

        public bool JoinWorldForTest(string worldID)
        {
            if (Sender == null || string.IsNullOrEmpty(worldID)) return false;
            Sender("WORLD_JOIN", new[] { worldID.Trim() });
            return true;
        }
#endif

        public void RequestWorldResync()
        {
            if (!IsInWorldSession || Sender == null) return;
            if (_worldResyncInFlight
                || !string.IsNullOrEmpty(_pendingWorldRestoreID)
                || Time.unscaledTime - _lastWorldResyncAt < 2f)
            {
#if BZM_E2E
                _worldResyncSuppressedForTest++;
#endif
                return;
            }
#if BZM_E2E
            _worldResyncRequestedForTest++;
#endif
            Plugin.ResetWorldAnnounce();
            _pendingWorldRestoreID = _worldSessionId;
            _worldRestoreRevision = 0;
            _hint.text = Loc.T("世界状态发生冲突，正在重新同步…",
                "World state changed concurrently; resynchronizing…");
        }

        private void StartWorldUpload(string slot)
        {
            List<string> paths; List<int> sizes; byte[] blob;
            if (!SaveFiles.ReadSlot(slot, out paths, out sizes, out blob) || blob == null || blob.Length == 0)
            {
                _hint.text = Loc.T("读取存档失败，无法导入", "Could not read save for import");
                return;
            }
            try { blob = SaveFiles.Gzip(blob); } catch { }
            _worldUploadBlob = blob;
            _worldUploadNext = 0;
            _worldUploadCount = (blob.Length + SaveFiles.ChunkSize - 1) / SaveFiles.ChunkSize;
            _worldUploadStarted = false;
            Sender("WORLD_IMPORT_BEGIN", new[] { _pendingWorldImportID, blob.Length.ToString(), paths.Count.ToString() });
            for (int i = 0; i < paths.Count; i++)
                Sender("WORLD_IMPORT_FILE", new[] { _pendingWorldImportID, paths[i], sizes[i].ToString() });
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

        // Starting a new game creates a new slot asynchronously. Keep tracking
        // the game rather than forcing the player to find and upload it by hand.
        private void TickNewGameWorldUpload()
        {
            if (string.IsNullOrEmpty(_pendingNewGameWorldID)
                || _worldUploadStarted || _newGameBaseline == null)
                return;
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
                if (!_newGameSaveRequested && Player.main != null
                    && !WaitScreen.IsWaiting)
                {
                    if (_newGameSaveAt == 0f) _newGameSaveAt = now + 2f;
                    else if (now >= _newGameSaveAt)
                    {
                        Plugin.Log.LogInfo("BZM: 新游戏已进入世界，触发首次保存");
                        if (SaveLoader.SaveCurrentGame())
                            _newGameSaveRequested = true;
                        else
                            _newGameSaveAt = now + 2f;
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
            // Two scans around a complete gameinfo.json avoid uploading a
            // slot while the game is still creating its initial files.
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
            _pendingWorldImportID = null;
            _pendingWorldImportSlot = null;
            _worldUploadBlob = null;
            _worldUploadStarted = false;
            _worldUploadNext = 0;

            if (_pendingNewGameWorldID == worldID)
            {
                _pendingNewGameWorldID = null;
                _newGameBaseline = null;
                _adoptCurrentGameWorldID = worldID;
                _hint.text = Loc.T("基础存档已上传，正在启动联机世界…",
                    "Base save uploaded; starting the online world…");
                if (Sender != null) Sender("WORLD_OPEN", new[] { worldID });
                return;
            }
            _hint.text = Loc.T("联机世界已创建", "Online world created");
            RequestWorldList();
            ShowPage(_worldHubPage);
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
                        for (int offset = 0; offset < blob.Length; offset += SaveFiles.ChunkSize, index++)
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
            TickNewGameWorldUpload();
            if (_worldUploadStarted && _worldUploadBlob != null && _hint != null)
            {
                int done = Math.Min(_worldUploadBlob.Length,
                    _worldUploadNext * SaveFiles.ChunkSize);
                _hint.text = string.Format(Loc.T("正在导入世界… {0}%", "Importing world… {0}%"),
                    done * 100 / Math.Max(1, _worldUploadBlob.Length));
            }
            if (!string.IsNullOrEmpty(_worldReadySlot))
            {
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
                _lastWorldResyncAt = Time.unscaledTime;
#if BZM_E2E
                _worldResyncSentForTest++;
#endif
                Plugin.ReportWorldSpatialMetadataForRestore();
                Sender("WORLD_RESTORE_REQ", new[] { restoreID });
            }
            if (_worldDownloading && _hint != null)
            {
                _hint.text = string.Format(Loc.T("正在下载世界存档… {0:0.0} MB",
                    "Downloading world save… {0:0.0} MB"),
                    _worldDownloadReceived / 1048576.0);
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
            string worldID = _worldDownloadID;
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
                        using (System.IO.MemoryStream compressed = new System.IO.MemoryStream(total))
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
                    if (packed.Length != total) throw new Exception("World save size mismatch");
                    byte[] raw = packed;
                    try { raw = SaveFiles.Gunzip(packed); } catch { }
                    string slot = SaveFiles.ProcessTempSlotName("world_" + worldID);
                    if (!SaveFiles.WriteSlot(slot, new List<string>(paths),
                        new List<int>(sizes), raw))
                        throw new Exception("Could not write world save");
                    _worldReadySlot = slot;
                    _worldSessionId = worldID;
                    _worldCoordinatorPid = _pendingWorldCoordinatorPid;
                    _pendingWorldRestoreID = worldID;
                }
                catch (Exception e)
                {
                    _worldDownloadError = "World download failed: " + e.Message;
                    Plugin.Log.LogWarning("BZM: World 下载失败: " + e);
                }
                finally { _worldDownloading = false; }
            });
            thread.IsBackground = true;
            thread.Name = "BZM-WorldDownload";
            thread.Start();
        }

        private void BuildWorldMembersPage()
        {
            _worldMembersPage = NewPage("WorldMembersPage");
            MakeButton(_worldMembersPage.transform, Loc.T("← 返回世界", "← Back to worlds"),
                new Vector2(-382f, 208f), new Vector2(160f, 42f),
                () => ShowPage(_worldHubPage));
            MakeButton(_worldMembersPage.transform, Loc.T("刷新", "Refresh"),
                new Vector2(368f, 208f), new Vector2(110f, 42f),
                () => RequestWorldMembers(_worldMembersWorldID));

            Text kicker = MakeText(_worldMembersPage.transform, Loc.T("世界成员", "WORLD MEMBERS"),
                14, TextAnchor.MiddleLeft, new Vector2(-330f, 164f), new Vector2(260f, 24f));
            kicker.color = UiStyle.Accent;
            _worldMembersSummary = MakeText(_worldMembersPage.transform, "",
                17, TextAnchor.MiddleLeft, new Vector2(70f, 164f), new Vector2(610f, 26f));
            _worldMembersSummary.color = UiStyle.TextDim;

            GameObject scrollGo = NewStretch("MemberScroll", _worldMembersPage.transform,
                new Vector2(50f, 54f), new Vector2(-50f, -132f));
            ScrollRect scroll = scrollGo.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 28f;
            GameObject viewport = NewStretch("Viewport", scrollGo.transform, Vector2.zero, Vector2.zero);
            viewport.AddComponent<Image>().color = new Color(0, 0, 0, 0.001f);
            viewport.AddComponent<Mask>().showMaskGraphic = false;
            scroll.viewport = viewport.GetComponent<RectTransform>();
            GameObject content = new GameObject("Content");
            content.transform.SetParent(viewport.transform, false);
            RectTransform crt = content.AddComponent<RectTransform>();
            crt.anchorMin = new Vector2(0f, 1f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0.5f, 1f);
            crt.anchoredPosition = Vector2.zero;
            crt.sizeDelta = Vector2.zero;
            VerticalLayoutGroup layout = content.AddComponent<VerticalLayoutGroup>();
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            layout.spacing = 12f;
            ContentSizeFitter fitter = content.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.content = crt;
            _worldMembersRoot = content.transform;
        }

        private void OpenWorldMembers(WorldEntry world)
        {
            _worldMembersWorldID = world.Id;
            _worldMembersWorldName = world.Name;
            _worldMembersOwnRole = world.Role;
            _worldMembers.Clear();
            if (_worldMembersSummary != null)
                _worldMembersSummary.text = world.Name + Loc.T(" · 正在读取成员…", " · Loading members…");
            ShowPage(_worldMembersPage);
            RequestWorldMembers(world.Id);
        }

        private void RequestWorldMembers(string worldID)
        {
            if (string.IsNullOrEmpty(worldID)) return;
            _worldMembers.Clear();
            if (_worldMembersRoot != null)
            {
                for (int i = _worldMembersRoot.childCount - 1; i >= 0; i--)
                    DestroyImmediate(_worldMembersRoot.GetChild(i).gameObject);
            }
            if (Sender != null) Sender("WORLD_MEMBERS_REQ", new[] { worldID });
        }

        private void RebuildWorldMembers()
        {
            if (_worldMembersRoot == null) return;
            for (int i = _worldMembersRoot.childCount - 1; i >= 0; i--)
                DestroyImmediate(_worldMembersRoot.GetChild(i).gameObject);
            if (_worldMembersSummary != null)
                _worldMembersSummary.text = _worldMembersWorldName + " · "
                    + _worldMembers.Count + Loc.T(" 个身份", " identities");
            for (int i = 0; i < _worldMembers.Count; i++)
                BuildWorldMemberRow(_worldMembers[i]);
        }

        private void BuildWorldMemberRow(WorldMemberEntry member)
        {
            GameObject row = new GameObject("MemberRow", typeof(RectTransform));
            row.transform.SetParent(_worldMembersRoot, false);
            Image background = row.AddComponent<Image>();
            background.sprite = UiStyle.Rounded;
            background.type = Image.Type.Sliced;
            background.color = UiStyle.Surface;
            AddOutline(row.transform);
            LayoutElement layout = row.AddComponent<LayoutElement>();
            layout.preferredHeight = 82f;
            layout.minHeight = 82f;

            Text identity = MakeText(row.transform, FriendlyIdentity(member.Identity),
                17, TextAnchor.MiddleLeft, new Vector2(-185f, 14f), new Vector2(410f, 26f));
            identity.horizontalOverflow = HorizontalWrapMode.Wrap;
            Text detail = MakeText(row.transform,
                RoleText(member.Role) + (member.Online
                    ? Loc.T(" · 在线", " · online")
                    : Loc.T(" · 离线", " · offline")),
                13, TextAnchor.MiddleLeft, new Vector2(-185f, -18f), new Vector2(410f, 22f));
            detail.color = member.Online ? UiStyle.Success : UiStyle.TextDim;

            bool creator = _worldMembersOwnRole == "creator";
            bool admin = _worldMembersOwnRole == "admin";
            bool canManage = creator || admin;
            if (!canManage) return;
            if (member.Role == "blocked")
            {
                if (creator)
                    AddMemberButton(row.transform, Loc.T("解除", "Unblock"),
                        new Vector2(260f, 0f), member, "unblock");
                return;
            }
            if (member.Role == "creator" ||
                (admin && member.Role == "admin")) return;

            AddMemberButton(row.transform,
                member.Role == "readonly" ? Loc.T("可编辑", "Allow edit") : Loc.T("只读", "Read only"),
                new Vector2(90f, 0f), member, "toggle-readonly");
            if (creator)
                AddMemberButton(row.transform,
                    member.Role == "admin" ? Loc.T("普通成员", "Member") : Loc.T("管理员", "Admin"),
                    new Vector2(198f, 0f), member, "toggle-admin");
            AddMemberButton(row.transform, Loc.T("踢出", "Remove"),
                new Vector2(306f, 0f), member, "kick", BtnKind.Danger);
        }

        private void AddMemberButton(
            Transform parent, string label, Vector2 position, WorldMemberEntry member,
            string action, BtnKind kind = BtnKind.Normal)
        {
            WorldMemberEntry captured = member;
            MakeButton(parent, label, position, new Vector2(100f, 32f), () =>
            {
                if (Sender == null) return;
                if (action == "kick")
                    Sender("WORLD_MEMBER_KICK", new[] { _worldMembersWorldID, captured.Identity });
                else if (action == "unblock")
                    Sender("WORLD_MEMBER_UNBLOCK", new[] { _worldMembersWorldID, captured.Identity });
                else if (action == "toggle-readonly")
                    Sender("WORLD_MEMBER_ROLE", new[]
                    {
                        _worldMembersWorldID, captured.Identity,
                        captured.Role == "readonly" ? "member" : "readonly"
                    });
                else if (action == "toggle-admin")
                    Sender("WORLD_MEMBER_ROLE", new[]
                    {
                        _worldMembersWorldID, captured.Identity,
                        captured.Role == "admin" ? "member" : "admin"
                    });
            }, kind);
        }

        private void OnWorldMemberUpdated(NetMessage msg)
        {
            string worldID = msg.Arg(0), target = msg.Arg(1), role = msg.Arg(2);
            if (worldID == _worldMembersWorldID)
                RequestWorldMembers(worldID);
            for (int i = 0; i < _worlds.Count; i++)
            {
                if (_worlds[i].Id == worldID && target == Plugin.CurrentPlayerIdentity)
                    _worlds[i].Role = role;
            }
            if (target != Plugin.CurrentPlayerIdentity) return;
            if (role == "blocked" || role == "unblocked")
            {
                if (role == "blocked") ClearWorldSession();
                _hint.text = role == "blocked"
                    ? Loc.T("你已被移出这个世界", "You were removed from this world")
                    : Loc.T("创建者已解除限制", "The creator restored your access");
                ShowPage(_worldHubPage);
                RequestWorldList();
            }
        }

        private static string FriendlyIdentity(string value)
        {
            if (value.StartsWith("steam:")) return "Steam · " + value.Substring(value.Length - 6);
            if (value.StartsWith("anon:")) return Loc.T("匿名玩家 · ", "Anonymous · ")
                + value.Substring(value.Length - 6).ToUpperInvariant();
            return value.Length > 24 ? value.Substring(0, 10) + "…" + value.Substring(value.Length - 8) : value;
        }

        private static string RoleText(string role)
        {
            switch (role)
            {
                case "creator": return Loc.T("创建者", "Creator");
                case "admin": return Loc.T("管理员", "Admin");
                case "readonly": return Loc.T("只读", "Read only");
                case "blocked": return Loc.T("已移出", "Blocked");
                default: return Loc.T("成员", "Member");
            }
        }

        private GameObject NewPage(string name)
        {
            GameObject page = new GameObject(name);
            page.transform.SetParent(_panel.transform, false);
            StretchAll(page.AddComponent<RectTransform>());
            return page;
        }

        private static GameObject NewStretch(string name, Transform parent, Vector2 min, Vector2 max)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = min; rt.offsetMax = max;
            return go;
        }

        private static Color StatusColor(string status)
        {
            if (status == "ACTIVE") return UiStyle.Success;
            if (status == "DELETING") return UiStyle.DangerSoft;
            if (status == "CREATING") return UiStyle.Warn;
            return UiStyle.Accent;
        }

        private static string PlayedText(long unix)
        {
            if (unix <= 0) return Loc.T("尚未游玩", "Never played");
            DateTime local = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
            return local.ToString("MM-dd HH:mm");
        }

        private static string WorldErrorText(string code)
        {
            switch (code)
            {
                case "world_store_unavailable": return Loc.T("服务器未启用持久世界存储", "World storage is disabled on the server");
                case "identity_required": return Loc.T("等待本机身份初始化", "Waiting for local identity");
                case "not_in_session": return Loc.T("你当前不在这个联机世界中", "You are not currently in this world session");
                case "not_creator": return Loc.T("只有创建者可以执行此操作", "Only the creator can do that");
                case "already_active": return Loc.T("世界正在另一场会话中运行", "The world already has an active session");
                case "world_limit": return Loc.T("已达到可创建世界数量上限", "World limit reached");
                case "not_member": return Loc.T("你还不是这个世界成员，请先通过世界 ID 加入", "Join this world by ID first");
                case "not_ready": return Loc.T("世界还没有可用的基础存档", "The world has no base save yet");
                case "not_coordinator": return Loc.T("只有当前协调者可以冻结世界", "Only the current coordinator can freeze the world");
                case "session_full": return Loc.T("世界人数已满", "This world is full");
                case "already_in_session": return Loc.T("请先离开当前房间", "Leave your current room first");
                case "session_conflict": return Loc.T("世界正在启动，请稍后重试", "The world is starting; try again");
                case "blocked": return Loc.T("你已被移出这个世界，需创建者解除限制", "The creator removed you from this world");
                case "forbidden": return Loc.T("当前角色无法执行此操作", "Your role cannot perform that action");
                case "coordinator_active": return Loc.T("请先让当前协调者冻结世界或完成交接", "The active coordinator must be handed off first");
                case "read_only":
                case "read_only_cannot_coordinate":
                    return Loc.T("你是只读成员，只能查看世界", "You are a read-only member");
                case "not_found":
                    return Loc.T("没有找到这个联机世界", "That persistent world was not found");
                case "invalid_import":
                    return Loc.T("导入的基础存档过大或不完整", "The imported base save is too large or incomplete");
                case "size_mismatch":
                    return Loc.T("上传的世界存档大小不一致", "The uploaded world save size does not match");
                case "invalid_max_players":
                    return Loc.T("世界人数上限无效", "The world player limit is invalid");
                case "invalid_identity":
                    return Loc.T("玩家身份格式无效", "The player identity is invalid");
                case "invalid_role":
                    return Loc.T("成员角色无效", "The member role is invalid");
                case "invalid_state":
                    return Loc.T("当前世界状态不允许此操作", "The world state does not allow that action");
                case "invalid_base_delta":
                    return Loc.T("基地变化数据无效，已拒绝写入", "The base delta was invalid and was rejected");
                case "invalid_entity_fields":
                    return Loc.T("实体字段无效，已拒绝写入", "The entity fields were invalid and were rejected");
                case "invalid_entity_cells":
                case "invalid_entity_cell":
                    return Loc.T("实体空间位置数据无效", "The entity position data was invalid");
                case "invalid_entity_kind":
                case "invalid_entity_loaded":
                    return Loc.T("实体类型或加载集合无效", "The entity kind or loaded set was invalid");
                case "invalid_entity_baseline":
                    return Loc.T("实体基线数据无效", "The entity baseline was invalid");
                case "invalid_topology_delta":
                case "topology_state_invalid":
                    return Loc.T("海蛟号拓扑数据无效，已保留旧连接", "The SeaTruck topology was invalid; the previous chain was kept");
                case "invalid_world_batch":
                    return Loc.T("世界批量状态无效", "The world state batch was invalid");
                case "invalid_player_state":
                    return Loc.T("玩家私人状态无效", "The private player state was invalid");
                case "simulation_not_owned":
                    return Loc.T("当前客户端没有该对象的模拟权", "This client does not own that simulation");
                case "state_unavailable":
                    return Loc.T("世界状态暂时不可用，请重新打开", "World state is temporarily unavailable; open it again");
                case "state_write_failed":
                    return Loc.T("世界状态保存失败，操作没有生效", "Saving world state failed; the action did not apply");
                case "internal_error":
                    return Loc.T("服务器内部错误，请查看服务器日志", "Server internal error; check the server log");
                default: return Loc.T("世界操作失败：", "World operation failed: ") + code;
            }
        }

        private static long ParseLong(string value) { long n; return long.TryParse(value, out n) ? n : 0; }
        private static ulong ParseULong(string value) { ulong n; return ulong.TryParse(value, out n) ? n : 0; }
    }
}
