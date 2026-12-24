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

        // ================= 存档选择 UI =================

        private GameObject _savePickPage;
        private Transform _savePickContent;
        private readonly List<Texture2D> _savePickTextures = new List<Texture2D>();
        private bool _saveSlotChosen;
        private Text _saveDescText;
        private bool _savePickForWorld;

        /// <summary>刷新"当前选了啥"（门口那一小行文字）。</summary>
        private void RefreshSaveSlots()
        {
            string[] slots = SaveFiles.ListSlots();

            if (!_saveSlotChosen)
            {
                _saveSlot = slots.Length > 0 ? slots[0] : "";   // 第一次：默认选第一个存档
            }
            else if (!string.IsNullOrEmpty(_saveSlot) && Array.IndexOf(slots, _saveSlot) < 0)
            {
                _saveSlot = "";   // 选过的存档没了 → 回落到新游戏
            }

            UpdateSlotHighlight();
        }

        private void UpdateSlotHighlight()
        {
            if (_saveDescText == null)
            {
                return;
            }

            if (!_saveSlotChosen)
            {
                _saveDescText.text = Loc.T("还没选（点左边选）", "Not selected yet (pick on the left)");
            }
            else if (string.IsNullOrEmpty(_saveSlot))
            {
                _saveDescText.text = Loc.T("已选：新游戏", "Selected: New Game");
            }
            else
            {
                _saveDescText.text = Loc.T("已选：", "Selected: ") + SaveFiles.Friendly(_saveSlot);
            }
        }

        // ---------------- 选择存档页（带截图，可滚动）----------------

        private void BuildSavePickPage()
        {
            _savePickPage = new GameObject("SavePickPage");
            _savePickPage.transform.SetParent(_panel.transform, false);
            RectTransform rt = _savePickPage.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            MakeButton(_savePickPage.transform, Loc.T("← 返回", "← Back"), new Vector2(-400f, 210f), new Vector2(130f, 44f),
                () => ShowPage(_savePickForWorld ? _worldCreatePage : _createPage));

            // ---- 滚动区域 ----
            GameObject scrollGo = new GameObject("Scroll");
            scrollGo.transform.SetParent(_savePickPage.transform, false);
            RectTransform srt = scrollGo.AddComponent<RectTransform>();
            srt.anchorMin = Vector2.zero;
            srt.anchorMax = Vector2.one;
            srt.offsetMin = new Vector2(60f, 30f);
            srt.offsetMax = new Vector2(-60f, -170f);

            ScrollRect scroll = scrollGo.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 45f;

            GameObject viewport = new GameObject("Viewport");
            viewport.transform.SetParent(scrollGo.transform, false);
            RectTransform vrt = viewport.AddComponent<RectTransform>();
            vrt.anchorMin = Vector2.zero;
            vrt.anchorMax = Vector2.one;
            vrt.offsetMin = Vector2.zero;
            vrt.offsetMax = Vector2.zero;
            Image vimg = viewport.AddComponent<Image>();
            vimg.color = new Color(0f, 0f, 0f, 0.28f);
            viewport.AddComponent<RectMask2D>();
            scroll.viewport = vrt;

            GameObject content = new GameObject("Content");
            content.transform.SetParent(viewport.transform, false);
            RectTransform crt = content.AddComponent<RectTransform>();
            crt.anchorMin = new Vector2(0f, 1f);
            crt.anchorMax = new Vector2(1f, 1f);
            crt.pivot = new Vector2(0.5f, 1f);
            crt.anchoredPosition = Vector2.zero;
            crt.sizeDelta = new Vector2(0f, 100f);

            VerticalLayoutGroup vlg = content.AddComponent<VerticalLayoutGroup>();
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandHeight = false;
            vlg.childForceExpandWidth = true;
            vlg.spacing = 8f;
            vlg.padding = new RectOffset(8, 8, 8, 8);

            ContentSizeFitter csf = content.AddComponent<ContentSizeFitter>();
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            scroll.content = crt;
            _savePickContent = content.transform;
        }

        /// <summary>重建存档列表（截图 + 时长/日期），带滚动。</summary>
        private void RebuildSavePickList()
        {
            if (_savePickContent == null)
            {
                return;
            }

            for (int i = _savePickContent.childCount - 1; i >= 0; i--)
            {
                DestroyImmediate(_savePickContent.GetChild(i).gameObject);
            }
            for (int i = 0; i < _savePickTextures.Count; i++)
            {
                if (_savePickTextures[i] != null)
                {
                    Destroy(_savePickTextures[i]);
                }
            }
            _savePickTextures.Clear();

            // 新游戏
            AddPickRow("", Loc.T("新游戏", "New Game"), Loc.T("从零开始一个全新的世界", "Start a brand new world from scratch"), null);

            string[] slots = SaveFiles.ListSlots();
            for (int i = 0; i < slots.Length; i++)
            {
                string slot = slots[i];

                // 跟游戏自己的存档列表一样：只显示 难度 + 时长 + 日期（不显示 slot0000）
                string mode = SaveFiles.ModeName(slot);
                string title = mode.Length > 0 ? mode : Loc.T("存档", "Save");
                string desc = SaveFiles.FriendlyTime(slot);

                Texture2D shot = SaveFiles.LoadScreenshot(slot);
                if (shot != null)
                {
                    _savePickTextures.Add(shot);
                }
                AddPickRow(slot, title, desc, shot);
            }
        }

        private void AddPickRow(string slot, string title, string desc, Texture2D shot)
        {
            string s = slot;
            bool selected = _saveSlot == slot;

            GameObject row = new GameObject("PickRow");
            row.transform.SetParent(_savePickContent, false);

            Image img = row.AddComponent<Image>();
            img.sprite = UiStyle.Rounded;
            img.type = Image.Type.Sliced;
            img.color = selected ? UiStyle.Accent : UiStyle.Btn;

            Button b = row.AddComponent<Button>();
            b.targetGraphic = img;
            ColorBlock cb = b.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.4f, 1.4f, 1.4f, 1f);
            cb.pressedColor = new Color(0.72f, 0.72f, 0.72f, 1f);
            cb.selectedColor = Color.white;
            cb.fadeDuration = 0.08f;
            b.colors = cb;

            b.onClick.AddListener(() =>
            {
                _saveSlot = s;
                _saveSlotChosen = true;
                if (_savePickForWorld)
                {
                    RefreshWorldCreateSummary();
                    ShowPage(_worldCreatePage);
                }
                else
                {
                    ShowPage(_createPage);     // 选完回创建页
                }
            });

            LayoutElement le = row.AddComponent<LayoutElement>();
            le.preferredHeight = shot != null ? 96f : 64f;
            le.minHeight = le.preferredHeight;

            float textLeft = 20f;

            if (shot != null)
            {
                GameObject shotGo = new GameObject("Shot");
                shotGo.transform.SetParent(row.transform, false);

                RawImage ri = shotGo.AddComponent<RawImage>();
                ri.texture = shot;
                ri.raycastTarget = false;

                RectTransform srt2 = shotGo.GetComponent<RectTransform>();
                srt2.anchorMin = srt2.anchorMax = new Vector2(0f, 0.5f);
                srt2.pivot = new Vector2(0f, 0.5f);
                srt2.anchoredPosition = new Vector2(12f, 0f);
                srt2.sizeDelta = new Vector2(128f, 72f);

                textLeft = 152f;
            }

            Text t = MakeText(row.transform, title, 20, TextAnchor.MiddleLeft,
                Vector2.zero, new Vector2(420f, 26f));
            RectTransform trt = t.GetComponent<RectTransform>();
            trt.anchorMin = trt.anchorMax = new Vector2(0f, 0.5f);
            trt.pivot = new Vector2(0f, 0.5f);
            trt.anchoredPosition = new Vector2(textLeft, shot != null ? 24f : 14f);
            trt.sizeDelta = new Vector2(420f, 26f);
            t.color = selected ? UiStyle.OnAccent : UiStyle.Text;

            if (!string.IsNullOrEmpty(desc))
            {
                Text d = MakeText(row.transform, desc, 15, TextAnchor.MiddleLeft,
                    Vector2.zero, new Vector2(420f, 22f));
                RectTransform drt = d.GetComponent<RectTransform>();
                drt.anchorMin = drt.anchorMax = new Vector2(0f, 0.5f);
                drt.pivot = new Vector2(0f, 0.5f);
                drt.anchoredPosition = new Vector2(textLeft, shot != null ? 0f : -14f);
                drt.sizeDelta = new Vector2(420f, 22f);
                d.color = selected ? new Color(0.03f, 0.1f, 0.11f, 0.85f) : UiStyle.TextDim;
            }

            // 游戏自己那几个黄色小图标（载具/基地/剧情）
            if (shot != null && !string.IsNullOrEmpty(slot))
            {
                string[] icons = SaveFiles.Badges(slot);
                float x = textLeft;
                float y = -24f;

                for (int i = 0; i < icons.Length; i++)
                {
                    Sprite sp = SaveIcons.Get(icons[i]);
                    if (sp == null)
                    {
                        continue;   // 拿不到图标就先跳过（下面还有兜底的文字）
                    }

                    GameObject ic = new GameObject("Icon_" + icons[i]);
                    ic.transform.SetParent(row.transform, false);

                    Image im = ic.AddComponent<Image>();
                    im.sprite = sp;
                    im.raycastTarget = false;
                    im.preserveAspect = true;

                    RectTransform irt = ic.GetComponent<RectTransform>();
                    irt.anchorMin = irt.anchorMax = new Vector2(0f, 0.5f);
                    irt.pivot = new Vector2(0f, 0.5f);
                    irt.anchoredPosition = new Vector2(x, y);
                    irt.sizeDelta = new Vector2(22f, 22f);

                    x += 26f;
                }

                // 拿不到图标就退回文字
                if (x <= textLeft)
                {
                    string[] names = SaveFiles.BadgeNames(slot);
                    if (names.Length > 0)
                    {
                        Text bd = MakeText(row.transform, string.Join("  ·  ", names), 14,
                            TextAnchor.MiddleLeft, Vector2.zero, new Vector2(420f, 20f));
                        RectTransform brt = bd.GetComponent<RectTransform>();
                        brt.anchorMin = brt.anchorMax = new Vector2(0f, 0.5f);
                        brt.pivot = new Vector2(0f, 0.5f);
                        brt.anchoredPosition = new Vector2(textLeft, y);
                        brt.sizeDelta = new Vector2(420f, 20f);
                        bd.color = selected ? new Color(0.03f, 0.1f, 0.11f, 0.9f) : UiStyle.Warn;
                    }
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
                _hint.text = Loc.T("读不到存档 ", "Can't read save ") + slot;
                return;
            }
            if (blob == null || blob.Length == 0)
            {
                _hint.text = Loc.T("这个存档是空的", "This save is empty");
                return;
            }

            // gzip 压缩（实测这存档只小 ~5%：数据本身已是高熵的；聊胜于无）
            int rawLen = blob.Length;
            try { blob = SaveFiles.Gzip(blob); } catch { }
            Plugin.Log.LogInfo("BZM: 存档 gzip " + rawLen + " → " + blob.Length);

            _uploadBlob = blob;
            _uploadTotal = blob.Length;
            _uploadNextChunk = 0;
            _uploading = true;
            _uploadChunkCount = (blob.Length + SaveFiles.ChunkSize - 1) / SaveFiles.ChunkSize;

            Sender("SAVE_BEGIN", new[] { blob.Length.ToString(), paths.Count.ToString() });
            for (int i = 0; i < paths.Count; i++)
            {
                Sender("SAVE_FILE", new[] { paths[i], sizes[i].ToString() });
            }

            // blob 改走 TCP（UDP/KCP 这条线被 QoS 限到 ~0.07MB/s；TCP 现在 ~4MB/s）
            _uploadTcp = true;
            string rid = _roomId;
            Thread th = new Thread(() => TcpUploadLoop(blob, rid));
            th.IsBackground = true;
            th.Name = "BZM-SaveUpTcp";
            th.Start();

            _hint.text = Loc.T("开始上传存档…", "Uploading save…");
        }

        private bool _uploadTcp;
        private int _uploadChunkCount;

        private void TcpUploadLoop(byte[] blob, string rid)
        {
            try
            {
                Net n = NetGetter != null ? NetGetter() : null;
                if (n == null) return;
                using (TcpClient tc = new TcpClient())
                {
                    tc.Connect(n.Host, n.Port);
                    NetworkStream ns = tc.GetStream();
                    byte[] head = Encoding.UTF8.GetBytes("SAVE_UP_TCP " + rid + " " + blob.Length + "\n");
                    ns.Write(head, 0, head.Length);
                    int idx = 0;
                    for (int off = 0; off < blob.Length; off += SaveFiles.ChunkSize, idx++)
                    {
                        int len = Math.Min(SaveFiles.ChunkSize, blob.Length - off);
                        byte[] part = new byte[len];
                        Buffer.BlockCopy(blob, off, part, 0, len);
                        byte[] b = Encoding.UTF8.GetBytes("UDATA " + idx + " " + SaveFiles.B64(part) + "\n");
                        ns.Write(b, 0, b.Length);
                        _uploadNextChunk = idx + 1;
                    }
                    byte[] tail = Encoding.UTF8.GetBytes("UDATA_END\n");
                    ns.Write(tail, 0, tail.Length);
                    ns.Flush();
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: TCP 上传失败: " + e.Message);
            }
        }

        private void TickUpload()
        {
            if (_uploadBlob == null)
            {
                _uploading = false;
                return;
            }

            if (_uploadTcp)
            {
                int doneTcp = Math.Min(_uploadTotal, _uploadNextChunk * SaveFiles.ChunkSize);
                if (_uploadNextChunk >= _uploadChunkCount)
                {
                    _uploading = false;
                    _uploadBlob = null;
                    _hint.text = string.Format(Loc.T("存档已上传（{0} KB）", "Save uploaded ({0} KB)"), _uploadTotal / 1024);
                }
                else
                {
                    _hint.text = string.Format(Loc.T("正在上传存档… {0}%", "Uploading save… {0}%"), doneTcp * 100 / Math.Max(1, _uploadTotal));
                }
                return;
            }

            // 每帧最多发 8 块（32KB），别把这一帧卡死
            int sent = 0;
            while (_uploadNextChunk * SaveFiles.ChunkSize < _uploadTotal && sent < 32)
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
                _hint.text = string.Format(Loc.T("存档已上传（{0} KB）", "Save uploaded ({0} KB)"), _uploadTotal / 1024);
            }
            else
            {
                _hint.text = string.Format(Loc.T("正在上传存档… {0}%", "Uploading save… {0}%"), done * 100 / Math.Max(1, _uploadTotal));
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
            _downTcp = false;

            _hint.text = Loc.T("正在获取存档…", "Fetching save…");
            Sender("SAVE_REQ", new string[0]);
        }

        private float _downStartAt;
        private float _downLogAt;
        private float _downLastProgressAt;
        private bool[] _downHave;

        private void OnSaveInfo(NetMessage msg)
        {
            _downTotal = msg.IntArg(0);
            _downChunkCount = (_downTotal + SaveFiles.ChunkSize - 1) / SaveFiles.ChunkSize;
            _downBuf = new byte[_downTotal];
            _downHave = new bool[_downChunkCount];
            _downReceived = 0;
            _downRequested = 0;
            _downStartAt = Time.unscaledTime;
            _downLogAt = Time.unscaledTime + 2f;
            _downLastProgressAt = Time.unscaledTime;
            Plugin.Log.LogInfo("BZM: 存档下载开始 total=" + _downTotal + " chunks=" + _downChunkCount + " chunkSize=" + SaveFiles.ChunkSize);
            StartTcpDownload();
        }

        private bool _downTcp;

        /// <summary>
        /// 存档 blob 改走一条专用 TCP 连接（连服务器的 TCP 7888，首条消息 "SAVE_TCP <roomId>"）。
        /// 这条线路上 KCP(UDP) 只有 ~0.07MB/s，TCP 能 0.66MB/s（ssh 实测）。
        /// 元数据（SAVE_INFO / SAVE_FILE）仍走原来的 KCP 通道。
        /// </summary>
        private void StartTcpDownload()
        {
            if (_downTcp) return;
            _downTcp = true;
            string rid = _roomId;
            Thread th = new Thread(() => TcpDownloadLoop(rid));
            th.IsBackground = true;
            th.Name = "BZM-SaveTcp";
            th.Start();
        }

        private void TcpDownloadLoop(string rid)
        {
            try
            {
                Net n = NetGetter != null ? NetGetter() : null;
                if (n == null) return;
                using (TcpClient tc = new TcpClient())
                {
                    tc.Connect(n.Host, n.Port);
                    NetworkStream ns = tc.GetStream();
                    byte[] req = Encoding.UTF8.GetBytes("SAVE_TCP " + rid + "\n");
                    ns.Write(req, 0, req.Length);
                    using (StreamReader sr = new StreamReader(ns, Encoding.UTF8, false, 65536))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (line == "SDATA_END") break;
                            if (!line.StartsWith("SDATA ")) continue;
                            int sp = line.IndexOf(' ', 6);
                            if (sp < 0) continue;
                            int idx;
                            if (!int.TryParse(line.Substring(6, sp - 6), out idx)) continue;
                            byte[] part = SaveFiles.UnB64(line.Substring(sp + 1));   // URL-safe base64（不是标准的 +/）
                            int off = idx * SaveFiles.ChunkSize;
                            if (off < 0 || off + part.Length > _downBuf.Length) continue;
                            Buffer.BlockCopy(part, 0, _downBuf, off, part.Length);
                            if (!_downHave[idx])
                            {
                                _downHave[idx] = true;
                                _downReceived++;
                                _downLastProgressAt = UnityEngine.Time.unscaledTime;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: TCP 下载存档失败: " + e.Message + " → 回退到 KCP 的 SAVE_GET");
                _downTcp = false;   // 回退：TickDownload 会重新发 SAVE_GET
            }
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
            if (_downHave != null && idx >= 0 && idx < _downHave.Length && !_downHave[idx])
            {
                _downHave[idx] = true;
                _downReceived++;
                _downLastProgressAt = Time.unscaledTime;
            }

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

            if (_downTcp)
            {
                if (_downReceived >= _downChunkCount)
                {
                    FinishDownload();
                    return;
                }
            }
            // 在途窗口：32 块 × 16KB = 512KB —— KCP 的发送窗口现在是 256 段(~300KB)，再大也塞不下
            while (!_downTcp && _downRequested < _downChunkCount && _downRequested - _downReceived < 32)
            {
                int want = Math.Min(32, _downChunkCount - _downRequested);
                Sender("SAVE_GET", new[] { _downRequested.ToString(), want.ToString() });
                _downRequested += want;
            }

            // 丢块补救：KCP 队列满了会丢(服务器 SendMessage 不阻塞)，3 秒没进展就把缺的块重发
            if (!_downTcp && _downHave != null && _downRequested >= _downChunkCount
                && Time.unscaledTime - _downLastProgressAt > 3f)
            {
                _downLastProgressAt = Time.unscaledTime;
                int i = 0, resent = 0;
                while (i < _downChunkCount && resent < 64)
                {
                    if (_downHave[i]) { i++; continue; }
                    int j = i;
                    while (j + 1 < _downChunkCount && !_downHave[j + 1] && resent + (j + 1 - i) < 64) j++;
                    int cnt = j - i + 1;
                    Sender("SAVE_GET", new[] { i.ToString(), cnt.ToString() });
                    resent += cnt;
                    i = j + 1;
                }
                Plugin.Log.LogWarning("BZM: 存档下载 3 秒没进展 → 重新要缺的块（还缺 " + (_downChunkCount - _downReceived) + "）");
            }

            int pct = Math.Min(100, _downReceived * SaveFiles.ChunkSize * 100 / Math.Max(1, _downTotal));
            _hint.text = string.Format(Loc.T("正在下载存档… {0}%", "Downloading save… {0}%"), pct);

            if (Time.unscaledTime >= _downLogAt)
            {
                _downLogAt = Time.unscaledTime + 2f;
                double sec = Math.Max(0.01, Time.unscaledTime - _downStartAt);
                Plugin.Log.LogInfo("BZM: 下载进度 " + _downReceived + "/" + _downChunkCount
                    + " = " + (_downReceived * SaveFiles.ChunkSize / 1048576.0).ToString("F1") + "MB"
                    + "  " + (_downReceived * SaveFiles.ChunkSize / 1048576.0 / sec).ToString("F2") + "MB/s");
            }
        }

        private void FinishDownload()
        {
            _downloading = false;

            string slot = SaveFiles.NewSlotName(_roomId);
            byte[] rawBuf = _downBuf;
            try
            {
                byte[] gun = SaveFiles.Gunzip(_downBuf);
                if (gun != null && gun.Length > 0) rawBuf = gun;
            }
            catch { }
            bool ok = SaveFiles.WriteSlot(slot, _downPaths, _downSizes, rawBuf);
            if (!ok)
            {
                _hint.text = Loc.T("存档写入失败（数据不完整）", "Save write failed (incomplete data)");
                return;
            }

            _downloadedRoom = _roomId;
            _downBuf = null;
            _roomSlotFingerprint = SaveFiles.Fingerprint(slot);
            _roomSlotCheckTimer = 0f;

            _hint.text = "";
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
                _hint.text = Loc.T("检测到保存 → 已同步到本地存档：「", "Save detected → synced to local save: “") + slot + "」";
                Toast(Loc.T("已保存到本地存档：", "Saved to local save: ") + slot);
                Plugin.Log.LogInfo("BZM: 游戏内保存 → 自动同步到 " + slot);
            }
        }
    }
}
