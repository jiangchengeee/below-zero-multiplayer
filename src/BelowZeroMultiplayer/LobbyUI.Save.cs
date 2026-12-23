using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 存档传输（M4.5）：房主上传、加入的人下载。
    /// 也是 partial class，跟 LobbyUI 是同一个对象。
    /// </summary>
    public partial class LobbyUI
    {
        // ---- 上传（房主） ----
        private bool _uploading;
        private byte[] _uploadBlob;
        private int _uploadTotal;
        private int _uploadNextChunk;

        // ---- 下载（加入的人） ----
        private bool _downloading;
        private int _downTotal;
        private int _downChunkCount;
        private int _downReceived;
        private int _downRequested;
        private byte[] _downBuf;
        private readonly List<string> _downPaths = new List<string>();
        private readonly List<int> _downSizes = new List<int>();
        private string _downloadedRoom;

        // 盯着"临时房间存档"有没有被游戏保存过（ESC → 保存游戏 会写这个槽）
        private long _roomSlotFingerprint;
        private float _roomSlotCheckTimer;

        // ---- 存档选择 ----
        private string _saveSlot;
        private Transform _saveSlotRoot;
        private readonly List<Button> _saveSlotButtons = new List<Button>();
        private Text _saveDescText;
        private readonly List<string> _saveSlotNames = new List<string>();

        // ================= 存档选择 UI =================

        /// <summary>把本地存档列成按钮（含"不传存档"）。每次打开创建页都刷新。</summary>
        private void RefreshSaveSlots()
        {
            if (_saveSlotRoot == null)
            {
                return;
            }

            for (int i = _saveSlotRoot.childCount - 1; i >= 0; i--)
            {
                DestroyImmediate(_saveSlotRoot.GetChild(i).gameObject);
            }
            _saveSlotButtons.Clear();
            _saveSlotNames.Clear();

            AddSlotButton("", "新游戏", 110f);

            string[] slots = SaveFiles.ListSlots();
            for (int i = 0; i < slots.Length; i++)
            {
                AddSlotButton(slots[i], slots[i], 140f);   // 按钮上只写槽名，别挤
            }

            // 默认选第一个真存档（没有就"不传"）
            if (string.IsNullOrEmpty(_saveSlot) || !_saveSlotNames.Contains(_saveSlot))
            {
                _saveSlot = slots.Length > 0 ? slots[0] : "";
            }
            UpdateSlotHighlight();
        }

        private void AddSlotButton(string slot, string label, float width)
        {
            string s = slot;
            Button b = MakeButton(_saveSlotRoot, label, Vector2.zero, new Vector2(width, 40f),
                () => { _saveSlot = s; UpdateSlotHighlight(); });

            LayoutElement le = b.gameObject.AddComponent<LayoutElement>();
            le.preferredWidth = width;
            le.preferredHeight = 40f;

            _saveSlotButtons.Add(b);
            _saveSlotNames.Add(slot);
        }

        private void UpdateSlotHighlight()
        {
            for (int i = 0; i < _saveSlotButtons.Count; i++)
            {
                SetButtonActive(_saveSlotButtons[i], _saveSlotNames[i] == _saveSlot);
            }

            // 选中项的描述写下面一行（按钮上放不下）
            if (_saveDescText != null)
            {
                if (string.IsNullOrEmpty(_saveSlot))
                {
                    _saveDescText.text = "新游戏：从零开始一个全新的世界";
                }
                else
                {
                    _saveDescText.text = "存档：" + SaveFiles.DescribeSlot(_saveSlot);
                }
            }
        }

        // ================= 上传 =================

        private void StartUpload(string slot)
        {
            if (string.IsNullOrEmpty(slot))
            {
                return;
            }

            List<string> paths;
            List<int> sizes;
            byte[] blob;
            if (!SaveFiles.ReadSlot(slot, out paths, out sizes, out blob))
            {
                _hint.text = "读不到存档 " + slot;
                return;
            }
            if (blob == null || blob.Length == 0)
            {
                _hint.text = "这个存档是空的";
                return;
            }

            _uploadBlob = blob;
            _uploadTotal = blob.Length;
            _uploadNextChunk = 0;
            _uploading = true;

            Sender("SAVE_BEGIN", new[] { blob.Length.ToString(), paths.Count.ToString() });
            for (int i = 0; i < paths.Count; i++)
            {
                Sender("SAVE_FILE", new[] { paths[i], sizes[i].ToString() });
            }

            _hint.text = "开始上传存档…";
        }

        private void TickUpload()
        {
            if (_uploadBlob == null)
            {
                _uploading = false;
                return;
            }

            // 每帧最多发 8 块（32KB），别把这一帧卡死
            int sent = 0;
            while (_uploadNextChunk * SaveFiles.ChunkSize < _uploadTotal && sent < 8)
            {
                int off = _uploadNextChunk * SaveFiles.ChunkSize;
                int len = Math.Min(SaveFiles.ChunkSize, _uploadTotal - off);

                byte[] part = new byte[len];
                Buffer.BlockCopy(_uploadBlob, off, part, 0, len);

                Sender("SAVE_CHUNK", new[] { _uploadNextChunk.ToString(), SaveFiles.B64(part) });

                _uploadNextChunk++;
                sent++;
            }

            int done = Math.Min(_uploadTotal, _uploadNextChunk * SaveFiles.ChunkSize);
            if (done >= _uploadTotal)
            {
                Sender("SAVE_END", new string[0]);
                _uploading = false;
                _uploadBlob = null;
                _hint.text = string.Format("存档已上传（{0} KB）", _uploadTotal / 1024);
            }
            else
            {
                _hint.text = string.Format("正在上传存档… {0}%", done * 100 / Math.Max(1, _uploadTotal));
            }
        }

        // ================= 下载 =================

        private void StartDownload()
        {
            _downloading = true;
            _downTotal = 0;
            _downChunkCount = 0;
            _downReceived = 0;
            _downRequested = 0;
            _downBuf = null;
            _downPaths.Clear();
            _downSizes.Clear();

            _hint.text = "正在获取存档…";
            Sender("SAVE_REQ", new string[0]);
        }

        private void OnSaveInfo(NetMessage msg)
        {
            _downTotal = msg.IntArg(0);
            _downChunkCount = (_downTotal + SaveFiles.ChunkSize - 1) / SaveFiles.ChunkSize;
            _downBuf = new byte[_downTotal];
            _downReceived = 0;
            _downRequested = 0;
        }

        private void OnSaveFileLine(NetMessage msg)
        {
            _downPaths.Add(msg.Arg(0));
            _downSizes.Add(msg.IntArg(1));
        }

        private void OnSaveChunk(NetMessage msg)
        {
            if (_downBuf == null)
            {
                return;
            }

            int idx = msg.IntArg(0);
            byte[] part;
            try
            {
                part = SaveFiles.UnB64(msg.Arg(1));
            }
            catch
            {
                return;
            }

            int off = idx * SaveFiles.ChunkSize;
            if (off < 0 || off + part.Length > _downBuf.Length)
            {
                return;
            }

            Buffer.BlockCopy(part, 0, _downBuf, off, part.Length);
            _downReceived++;

            if (_downReceived >= _downChunkCount)
            {
                FinishDownload();
            }
        }

        private void TickDownload()
        {
            if (_downChunkCount <= 0)
            {
                return;
            }

            // 保持 8 块左右的"在途"窗口：收到一批再要下一批
            while (_downRequested < _downChunkCount && _downRequested - _downReceived < 8)
            {
                int want = Math.Min(16, _downChunkCount - _downRequested);
                Sender("SAVE_GET", new[] { _downRequested.ToString(), want.ToString() });
                _downRequested += want;
            }

            int pct = Math.Min(100, _downReceived * SaveFiles.ChunkSize * 100 / Math.Max(1, _downTotal));
            _hint.text = string.Format("正在下载存档… {0}%", pct);
        }

        private void FinishDownload()
        {
            _downloading = false;

            string slot = SaveFiles.NewSlotName(_roomId);
            bool ok = SaveFiles.WriteSlot(slot, _downPaths, _downSizes, _downBuf);
            if (!ok)
            {
                _hint.text = "存档写入失败（数据不完整）";
                return;
            }

            _downloadedRoom = _roomId;
            _downBuf = null;
            _roomSlotFingerprint = SaveFiles.Fingerprint(slot);
            _roomSlotCheckTimer = 0f;

            _hint.text = "存档已就绪：「" + slot + "」";
            Toast("存档已就绪，正在进入游戏…");
            Plugin.Log.LogInfo("BZM: 存档已下载并写入 " + slot);

            // 直接进游戏（这是房主存档的副本，你在这里的进度不会同步给房主）
            SetOpen(false);   // 先关弹窗，不然进游戏后玩家动不了
            SaveLoader.Load(slot);
        }

        // ================= 每帧调用 =================

        private void TickSave()
        {
            if (_uploading)
            {
                TickUpload();
            }
            if (_downloading)
            {
                TickDownload();
            }
            WatchRoomSlot();
            WatchHostSlot();
        }

        /// <summary>
        /// 盯着临时房间存档：游戏里按"保存游戏"会写到 bzm_&lt;房间id&gt;，
        /// 而它是用完即弃的（下次启动就删）—— 所以一发现被保存过，
        /// 就自动同步一份到永久槽 saved_&lt;房间id&gt;。
        /// </summary>
        private void WatchRoomSlot()
        {
            if (string.IsNullOrEmpty(_roomId) || _downloadedRoom != _roomId)
            {
                return;
            }

            _roomSlotCheckTimer += Time.unscaledDeltaTime;
            if (_roomSlotCheckTimer < 2f)
            {
                return;
            }
            _roomSlotCheckTimer = 0f;

            long fp = SaveFiles.Fingerprint("bzm_" + _roomId);
            if (fp == 0)
            {
                return;
            }

            if (_roomSlotFingerprint == 0)
            {
                _roomSlotFingerprint = fp;   // 第一次：只记基线
                return;
            }

            if (fp == _roomSlotFingerprint)
            {
                return;
            }

            _roomSlotFingerprint = fp;

            string slot = SaveFiles.SaveCopy(_roomId);
            if (slot != null)
            {
                _hint.text = "检测到保存 → 已同步到本地存档：「" + slot + "」";
                Toast("已保存到本地存档：" + slot);
                Plugin.Log.LogInfo("BZM: 游戏内保存 → 自动同步到 " + slot);
            }
        }
    }
}
