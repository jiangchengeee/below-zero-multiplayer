using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>Manage rooms created by or joined by the local identity.</summary>
    public partial class LobbyUI
    {
        private sealed class TransferCandidate
        {
            public string Identity;
            public string Name;
            public bool Online;
        }

        private GameObject _myRoomsPage;
        private Transform _myCreatedRoot;
        private Transform _myJoinedRoot;
        private Text _myCreatedHeader;
        private Text _myJoinedHeader;
        private GameObject _transferPage;
        private Text _transferTitle;
        private Text _transferHint;
        private Transform _transferRoot;
        private RoomEntry _transferRoom;
        private GameObject _detailReturnPage;
        private bool _listForMyRooms;
        private readonly List<TransferCandidate> _transferCandidates =
            new List<TransferCandidate>();

        private void BuildMyRoomsPage()
        {
            _myRoomsPage = new GameObject("MyRoomsPage");
            _myRoomsPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _myRoomsPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            MakeButton(_myRoomsPage.transform, Loc.T("← 返回大厅", "← Back to lobby"),
                new Vector2(-390f, 208f), new Vector2(150f, 42f), () =>
                {
                    ShowPage(_lobbyPage);
                    RequestRoomList(null);
                });
            MakeButton(_myRoomsPage.transform, Loc.T("刷新", "Refresh"),
                new Vector2(390f, 208f), new Vector2(110f, 42f),
                () => RequestRoomList(null, true));

            MakeBox(_myRoomsPage.transform, new Vector2(-230f, -20f),
                new Vector2(430f, 400f), UiStyle.Surface);
            MakeBox(_myRoomsPage.transform, new Vector2(230f, -20f),
                new Vector2(430f, 400f), UiStyle.Surface);

            _myCreatedHeader = MakeText(_myRoomsPage.transform,
                Loc.T("我创建的", "Created by me"), 20, TextAnchor.MiddleLeft,
                new Vector2(-230f, 160f), new Vector2(390f, 28f));
            _myCreatedHeader.color = UiStyle.Accent;
            _myJoinedHeader = MakeText(_myRoomsPage.transform,
                Loc.T("我加入的", "Joined by me"), 20, TextAnchor.MiddleLeft,
                new Vector2(230f, 160f), new Vector2(390f, 28f));
            _myJoinedHeader.color = UiStyle.Accent;

            _myCreatedRoot = BuildScrollList(_myRoomsPage.transform,
                "CreatedRooms", new Vector2(-230f, -35f), new Vector2(410f, 340f));
            _myJoinedRoot = BuildScrollList(_myRoomsPage.transform,
                "JoinedRooms", new Vector2(230f, -35f), new Vector2(410f, 340f));
        }

        private Transform BuildScrollList(
            Transform parent, string name, Vector2 position, Vector2 size)
        {
            GameObject scrollGo = new GameObject(name);
            scrollGo.transform.SetParent(parent, false);
            RectTransform srt = scrollGo.AddComponent<RectTransform>();
            srt.anchorMin = srt.anchorMax = new Vector2(0.5f, 0.5f);
            srt.pivot = new Vector2(0.5f, 0.5f);
            srt.anchoredPosition = position;
            srt.sizeDelta = size;
            Image hit = scrollGo.AddComponent<Image>();
            hit.color = new Color(0f, 0f, 0f, 0.001f);
            ScrollRect scroll = scrollGo.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 35f;

            GameObject viewport = new GameObject("Viewport");
            viewport.transform.SetParent(scrollGo.transform, false);
            RectTransform vrt = viewport.AddComponent<RectTransform>();
            StretchAll(vrt);
            viewport.AddComponent<RectMask2D>();
            scroll.viewport = vrt;

            GameObject content = new GameObject("Content");
            content.transform.SetParent(viewport.transform, false);
            RectTransform crt = content.AddComponent<RectTransform>();
            crt.anchorMin = new Vector2(0f, 1f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0.5f, 1f);
            crt.anchoredPosition = Vector2.zero;
            crt.sizeDelta = new Vector2(0f, 80f);
            VerticalLayoutGroup layout = content.AddComponent<VerticalLayoutGroup>();
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            layout.spacing = 8f;
            layout.padding = new RectOffset(4, 4, 4, 4);
            ContentSizeFitter fitter = content.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.content = crt;
            return content.transform;
        }

        private void BuildTransferPage()
        {
            _transferPage = new GameObject("TransferPage");
            _transferPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _transferPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            MakeButton(_transferPage.transform, Loc.T("← 返回", "← Back"),
                new Vector2(-390f, 208f), new Vector2(130f, 42f), () =>
                {
                    ShowPage(_myRoomsPage);
                    RequestRoomList(null, true);
                });
            _transferTitle = MakeText(_transferPage.transform, "", 22,
                TextAnchor.MiddleCenter, new Vector2(0f, 166f), new Vector2(820f, 36f));
            _transferTitle.color = UiStyle.Accent;

            GameObject list = new GameObject("TransferCandidates");
            list.transform.SetParent(_transferPage.transform, false);
            RectTransform lrt = list.AddComponent<RectTransform>();
            lrt.anchorMin = lrt.anchorMax = new Vector2(0.5f, 0.5f);
            lrt.pivot = new Vector2(0.5f, 0.5f);
            lrt.anchoredPosition = new Vector2(0f, 10f);
            lrt.sizeDelta = new Vector2(650f, 300f);
            VerticalLayoutGroup layout = list.AddComponent<VerticalLayoutGroup>();
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            layout.spacing = 8f;
            _transferRoot = list.transform;

            _transferHint = MakeText(_transferPage.transform, "", 17,
                TextAnchor.MiddleCenter, new Vector2(0f, -240f), new Vector2(820f, 30f));
            _transferHint.color = UiStyle.TextDim;
        }

        private void OpenMyRooms()
        {
            ShowPage(_myRoomsPage);
            RequestRoomList(null, true);
        }

#if BZM_E2E
        public bool OpenMyRoomsPageForPreview()
        {
            if (_panel == null) return false;
            SetOpen(true);
            OpenMyRooms();
            return true;
        }
#endif

        private void ReturnFromRoomDetail()
        {
            if (_detailReturnPage == _myRoomsPage)
            {
                ShowPage(_myRoomsPage);
                RequestRoomList(null, true);
                return;
            }
            ShowPage(_lobbyPage);
        }

        private void ClearMyRoomLists()
        {
            ClearRoomCards(_myCreatedRoot);
            ClearRoomCards(_myJoinedRoot);
        }

        private static void ClearRoomCards(Transform root)
        {
            if (root == null) return;
            for (int i = root.childCount - 1; i >= 0; i--)
                DestroyImmediate(root.GetChild(i).gameObject);
        }

        private void RebuildMyRooms()
        {
            if (_myRoomsPage == null) return;
            ClearMyRoomLists();
            List<RoomEntry> created = new List<RoomEntry>();
            List<RoomEntry> joined = new List<RoomEntry>();
            for (int i = 0; i < _rooms.Count; i++)
            {
                RoomEntry room = _rooms[i];
                if (room.Role == "creator") created.Add(room);
                else if (room.Role == "member") joined.Add(room);
            }
            _myCreatedHeader.text = Loc.T("我创建的  ", "Created by me  ") + created.Count;
            _myJoinedHeader.text = Loc.T("我加入的  ", "Joined by me  ") + joined.Count;
            if (created.Count == 0) AddManageEmpty(_myCreatedRoot, Loc.T("还没有创建房间", "No created rooms"));
            else for (int i = 0; i < created.Count; i++) AddCreatedRoomRow(created[i]);
            if (joined.Count == 0) AddManageEmpty(_myJoinedRoot, Loc.T("还没有加入房间", "No joined rooms"));
            else for (int i = 0; i < joined.Count; i++) AddJoinedRoomRow(joined[i]);
        }

        private void AddManageEmpty(Transform root, string text)
        {
            Text empty = MakeText(root, text, 16, TextAnchor.MiddleCenter,
                Vector2.zero, new Vector2(380f, 34f));
            empty.color = UiStyle.TextDim;
            LayoutElement le = empty.gameObject.AddComponent<LayoutElement>();
            le.preferredHeight = 40f;
            le.minHeight = 40f;
        }

        private Button AddManageRow(Transform root, float height)
        {
            Button row = MakeButton(root, "", Vector2.zero, new Vector2(400f, height), null);
            Text placeholder = row.GetComponentInChildren<Text>(true);
            if (placeholder != null) placeholder.gameObject.SetActive(false);
            LayoutElement le = row.gameObject.AddComponent<LayoutElement>();
            le.preferredHeight = height;
            le.minHeight = height;
            MakeBox(row.transform, new Vector2(-193f, 0f),
                new Vector2(3f, height - 18f), UiStyle.Accent);
            return row;
        }

        private void AddCreatedRoomRow(RoomEntry room)
        {
            RoomEntry captured = room;
            Button row = AddManageRow(_myCreatedRoot, 92f);
            AddManageName(row.transform, room, new Vector2(-58f, 24f), 260f);
            MakeButton(row.transform, Loc.T("查看", "View"), new Vector2(-135f, -24f),
                new Vector2(80f, 30f), () => ShowRoomDetail(captured));
            MakeButton(row.transform, Loc.T("转让", "Transfer"), new Vector2(-45f, -24f),
                new Vector2(80f, 30f), () => OpenTransferPage(captured));
            MakeButton(row.transform, Loc.T("删除", "Delete"), new Vector2(45f, -24f),
                new Vector2(80f, 30f), () => DeleteManagedRoom(captured), BtnKind.Danger);
            MakeButton(row.transform, Loc.T("退出", "Leave"), new Vector2(135f, -24f),
                new Vector2(80f, 30f), () => LeaveManagedRoom(captured));
        }

        private void AddJoinedRoomRow(RoomEntry room)
        {
            RoomEntry captured = room;
            Button row = AddManageRow(_myJoinedRoot, 66f);
            AddManageName(row.transform, room, new Vector2(-55f, 12f), 260f);
            MakeButton(row.transform, Loc.T("查看", "View"), new Vector2(30f, -16f),
                new Vector2(90f, 28f), () => ShowRoomDetail(captured));
            MakeButton(row.transform, Loc.T("退出", "Leave"), new Vector2(130f, -16f),
                new Vector2(90f, 28f), () => LeaveManagedRoom(captured));
        }

        private void AddManageName(Transform row, RoomEntry room, Vector2 pos, float width)
        {
            Text name = MakeText(row, TruncateRoomName(room.Name), 18,
                TextAnchor.MiddleLeft, pos, new Vector2(width, 30f));
            name.color = UiStyle.Text;
            name.horizontalOverflow = HorizontalWrapMode.Wrap;
            name.verticalOverflow = VerticalWrapMode.Truncate;
            name.resizeTextForBestFit = true;
            name.resizeTextMinSize = 12;
            name.resizeTextMaxSize = 18;
            Text count = MakeText(row, room.Count + "/" + room.Max, 15,
                TextAnchor.MiddleCenter, new Vector2(150f, pos.y), new Vector2(70f, 24f));
            count.color = UiStyle.TextDim;
        }

        private void DeleteManagedRoom(RoomEntry room)
        {
            if (Sender == null) return;
            _hint.text = Loc.T("正在删除房间…", "Deleting room…");
            Sender("WORLD_DELETE", new[] { room.Id });
        }

        private void LeaveManagedRoom(RoomEntry room)
        {
            if (Sender == null) return;
            _hint.text = Loc.T("正在退出房间…", "Leaving room…");
            Sender("WORLD_LEAVE_ROOM", new[] { room.Id });
        }

        private void OpenTransferPage(RoomEntry room)
        {
            _transferRoom = room;
            _transferCandidates.Clear();
            _transferTitle.text = room.Name + Loc.T(" · 选择新房主", " · Choose a new host");
            _transferHint.text = Loc.T("正在读取成员…", "Loading members…");
            RebuildTransferList();
            ShowPage(_transferPage);
            if (Sender != null) Sender("WORLD_MEMBERS_REQ", new[] { room.Id });
        }

        private void AddTransferCandidate(
            string worldID, string id, string role, bool online, string displayName)
        {
            if (_transferRoom == null || _transferRoom.Id != worldID ||
                role == "creator" || string.IsNullOrEmpty(id)) return;
            for (int i = 0; i < _transferCandidates.Count; i++)
            {
                if (_transferCandidates[i].Identity != id) continue;
                _transferCandidates[i].Name = string.IsNullOrEmpty(displayName)
                    ? FriendlyIdentity(id) : displayName;
                _transferCandidates[i].Online = online;
                return;
            }
            _transferCandidates.Add(new TransferCandidate
            {
                Identity = id,
                Name = string.IsNullOrEmpty(displayName) ? FriendlyIdentity(id) : displayName,
                Online = online,
            });
        }

        private void FinishTransferMembers(string worldID)
        {
            if (_transferRoom == null || _transferRoom.Id != worldID) return;
            _transferHint.text = _transferCandidates.Count == 0
                ? Loc.T("还没有可转让的成员", "No other member to transfer to")
                : Loc.T("选择成员后，对方会成为新房主", "Choose a member to become the new host");
            RebuildTransferList();
        }

        private void RebuildTransferList()
        {
            ClearRoomCards(_transferRoot);
            for (int i = 0; i < _transferCandidates.Count; i++)
            {
                TransferCandidate candidate = _transferCandidates[i];
                Button row = AddManageRow(_transferRoot, 62f);
                Text name = MakeText(row.transform, TruncateMemberName(candidate.Name), 18,
                    TextAnchor.MiddleLeft, new Vector2(-90f, 0f), new Vector2(260f, 30f));
                name.color = UiStyle.Text;
                Text status = MakeText(row.transform,
                    candidate.Online ? Loc.T("在线", "Online") : Loc.T("离线", "Offline"),
                    15, TextAnchor.MiddleCenter, new Vector2(65f, 0f), new Vector2(70f, 26f));
                status.color = candidate.Online ? UiStyle.Success : UiStyle.TextDim;
                string identity = candidate.Identity;
                MakeButton(row.transform, Loc.T("设为房主", "Make host"),
                    new Vector2(170f, 0f), new Vector2(120f, 32f), () =>
                    {
                        if (Sender == null || _transferRoom == null) return;
                        _transferHint.text = Loc.T("正在转让房主…", "Transferring host…");
                        Sender("WORLD_TRANSFER_CREATOR",
                            new[] { _transferRoom.Id, identity });
                    }, BtnKind.Primary);
            }
        }
    }
}
