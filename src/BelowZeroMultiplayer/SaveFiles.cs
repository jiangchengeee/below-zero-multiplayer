using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 存档文件的读写。
    ///
    /// 存档位置跟游戏自己算的一样（见 PlatformServicesSteam.Initialize）：
    ///
    ///     Directory.GetParent(Application.dataPath) + "SNAppData/SavedGames"
    ///
    /// macOS 上 Application.dataPath 指向 app 包内部，所以实际路径是：
    ///     SubnauticaZero.app/SNAppData/SavedGames/slot0000/
    ///
    /// 一个存档就是一个文件夹（20 个文件、约 9.6MB）。
    /// </summary>
    public static class SaveFiles
    {
        public const int ChunkSize = 16384;   // 要和 server saveChunkSize 一致

        /// <summary>SavedGames 目录。</summary>
        public static string Root
        {
            get
            {
                string full = Directory.GetParent(Application.dataPath).FullName;
                return Path.Combine(Path.Combine(full, "SNAppData"), "SavedGames");
            }
        }

        /// <summary>列出本地存档（slot* 这种目录，按名字排序）。</summary>
        public static string[] ListSlots()
        {
            try
            {
                if (!Directory.Exists(Root))
                {
                    return new string[0];
                }

                string[] dirs = Directory.GetDirectories(Root, "slot*");
                List<string> names = new List<string>();
                for (int i = 0; i < dirs.Length; i++)
                {
                    names.Add(Path.GetFileName(dirs[i]));
                }
                names.Sort(StringComparer.Ordinal);
                return names.ToArray();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 列存档失败: " + e.Message);
                return new string[0];
            }
        }

        /// <summary>
        /// 读一个存档：把所有文件按路径排序后首尾相接成一个 blob，
        /// 同时返回清单（相对路径 + 大小）。
        ///
        /// 为什么拍成一个 blob：协议是一行一条消息，传一个字节流比分文件传简单得多；
        /// 清单负责把 blob 再切回一个个文件。
        /// </summary>
        public static bool ReadSlot(string slot, out List<string> paths, out List<int> sizes, out byte[] blob)
        {
            paths = new List<string>();
            sizes = new List<int>();
            blob = null;

            string dir = Path.Combine(Root, slot);
            if (!Directory.Exists(dir))
            {
                return false;
            }

            try
            {
                List<string> rels = new List<string>();
                collect(dir, "", rels);
                rels.Sort(StringComparer.Ordinal);

                using (MemoryStream ms = new MemoryStream())
                {
                    for (int i = 0; i < rels.Count; i++)
                    {
                        byte[] data = File.ReadAllBytes(Path.Combine(dir, rels[i]));
                        paths.Add(rels[i]);
                        sizes.Add(data.Length);
                        ms.Write(data, 0, data.Length);
                    }
                    blob = ms.ToArray();
                }
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 读存档失败: " + e.Message);
                return false;
            }
        }

        private static void collect(string root, string rel, List<string> outList)
        {
            string dir = rel.Length == 0 ? root : Path.Combine(root, rel);

            string[] files = Directory.GetFiles(dir);
            for (int i = 0; i < files.Length; i++)
            {
                outList.Add(rel.Length == 0 ? Path.GetFileName(files[i]) : rel + "/" + Path.GetFileName(files[i]));
            }

            string[] subDirs = Directory.GetDirectories(dir);
            for (int i = 0; i < subDirs.Length; i++)
            {
                string name = Path.GetFileName(subDirs[i]);
                collect(root, rel.Length == 0 ? name : rel + "/" + name, outList);
            }
        }

        /// <summary>把 blob 按清单写回成文件夹。</summary>
        public static bool WriteSlot(string slot, List<string> paths, List<int> sizes, byte[] blob)
        {
            string dir = Path.Combine(Root, slot);
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
                Directory.CreateDirectory(dir);

                long offset = 0;
                for (int i = 0; i < paths.Count && i < sizes.Count; i++)
                {
                    string target = Path.Combine(dir, paths[i].Replace('/', Path.DirectorySeparatorChar));
                    string parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    int size = sizes[i];
                    if (offset + size > blob.Length)
                    {
                        return false;   // 数据不完整
                    }

                    byte[] data = new byte[size];
                    Buffer.BlockCopy(blob, (int)offset, data, 0, size);
                    File.WriteAllBytes(target, data);
                    offset += size;
                }

                return offset == blob.Length;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 写存档失败: " + e.Message);
                return false;
            }
        }

        /// <summary>只要"时长 · 日期"这部分（不含槽名）。</summary>
        public static string DescribeSlotInfo(string slot)
        {
            string full = DescribeSlot(slot);
            if (full.StartsWith(slot, StringComparison.Ordinal))
            {
                return full.Substring(slot.Length).TrimStart(' ', '·').Trim();
            }
            return full;
        }

        public static byte[] LoadScreenshotBytes(string slot)
        {
            try
            {
                string path = Path.Combine(Root, slot, "screenshot.jpg");
                if (!File.Exists(path)) return null;
                return File.ReadAllBytes(path);
            }
            catch { return null; }
        }

        /// <summary>读存档的截图（screenshot.jpg）当贴图用。读不到返回 null。</summary>
        public static Texture2D LoadScreenshot(string slot)
        {
            try
            {
                string path = Path.Combine(Root, slot, "screenshot.jpg");
                if (!File.Exists(path))
                {
                    return null;
                }
                byte[] bytes = File.ReadAllBytes(path);
                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.LoadImage(bytes);
                return tex;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>存档的游玩时长（秒）。读不到返回 0。</summary>
        public static long GameTimeSeconds(string slot)
        {
            try
            {
                string path = Path.Combine(Root, slot, "gameinfo.json");
                return File.Exists(path) ? FindLong(File.ReadAllText(path), "\"gameTime\":") : 0;
            }
            catch { return 0; }
        }

        /// <summary>存档的最后保存时间（.NET ticks）。读不到返回 0。</summary>
        public static long SaveDateTicks(string slot)
        {
            try
            {
                string path = Path.Combine(Root, slot, "gameinfo.json");
                return File.Exists(path) ? FindLong(File.ReadAllText(path), "\"dateTicks\":") : 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 跟游戏自己的存档列表一样的一句话：'生存 · 17 小时 26 分钟 · 09-04'。
        /// 不显示 slot0000 这种内部槽名。
        /// </summary>
        public static string Friendly(string slot)
        {
            string mode = ModeName(slot);
            string desc = FriendlyTime(slot);
            if (mode.Length > 0 && desc.Length > 0) return mode + "  ·  " + desc;
            if (mode.Length > 0) return mode;
            if (desc.Length > 0) return desc;
            return slot;
        }

        /// <summary>'时长 · 日期'（用游戏自己的格式化函数）。</summary>
        public static string FriendlyTime(string slot)
        {
            try
            {
                int gt = (int)GameTimeSeconds(slot);
                long ticks = SaveDateTicks(slot);
                string len = gt > 0 ? Utils.PrettifyTime(gt) : "";
                string date = ticks > 0 ? Utils.PrettifyDate(ticks) : "";
                if (len.Length > 0 && date.Length > 0) return len + "  ·  " + date;
                if (len.Length > 0) return len;
                if (date.Length > 0) return date;
            }
            catch
            {
                // 语言没加载好 → 退回自己的格式
            }
            return DescribeSlotInfo(slot);
        }

        private static bool FindBool(string text, string key)
        {
            int i = text.IndexOf(key, StringComparison.Ordinal);
            if (i < 0)
            {
                return false;
            }
            int start = i + key.Length;
            while (start < text.Length && (text[start] == ' ' || text[start] == '\t'))
            {
                start++;
            }
            return string.CompareOrdinal(text, start, "true", 0, 4) == 0;
        }

        /// <summary>
        /// 游戏存档列表里那几个黄色小图标（有没有造出载具/基地/剧情进度）。
        /// 字段跟游戏自己的一样：seatruckPresent / snowfoxPresent / exosuitPresent /
        /// basePresent / alanInHead / alanInBody。
        /// </summary>
        public static string[] Badges(string slot)
        {
            List<string> outList = new List<string>();
            try
            {
                string path = Path.Combine(Root, slot, "gameinfo.json");
                if (!File.Exists(path))
                {
                    return new string[0];
                }

                string text = File.ReadAllText(path);
                if (FindBool(text, "\"alanInHead\":")) outList.Add("SavedAlanInHead");
                if (FindBool(text, "\"seatruckPresent\":")) outList.Add("SavedSeatruck");
                if (FindBool(text, "\"snowfoxPresent\":")) outList.Add("SavedSnowfox");
                if (FindBool(text, "\"exosuitPresent\":")) outList.Add("SavedExo");
                if (FindBool(text, "\"alanInBody\":")) outList.Add("SavedAlanInBody");
            }
            catch { }
            return outList.ToArray();
        }

        /// <summary>把图标 key 换成中文名（拿不到图标时兜底用）。</summary>
        public static string[] BadgeNames(string slot)
        {
            string[] keys = Badges(slot);
            List<string> outList = new List<string>();
            for (int i = 0; i < keys.Length; i++)
            {
                switch (keys[i])
                {
                    case "SavedSeatruck": outList.Add("海蛟号"); break;
                    case "SavedSnowfox": outList.Add("雪狐号"); break;
                    case "SavedExo": outList.Add("海虾号"); break;
                    case "SavedAlanInHead":
                    case "SavedAlanInBody": outList.Add("剧情"); break;
                }
            }
            return outList.ToArray();
        }

        /// <summary>难度名（gameModePresetId 对应的中文）。</summary>
        public static string ModeName(string slot)
        {
            try
            {
                string path = Path.Combine(Root, slot, "gameinfo.json");
                if (!File.Exists(path))
                {
                    return "";
                }
                long id = FindLong(File.ReadAllText(path), "\"gameModePresetId\":");
                switch (id)
                {
                    case 0: return Loc.T("生存", "Survival");
                    case 1: return Loc.T("自由", "Freedom");
                    case 2: return Loc.T("硬核", "Hardcore");
                    case 3: return Loc.T("创造", "Creative");
                    case 100: return Loc.T("自定义", "Custom");
                    default: return "";
                }
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// 给一个存档起个"人能看懂"的名字：槽名 + 游玩时长 + 最后保存日期。
        /// 数据来自这个槽里的 gameinfo.json（就是游戏自己存的那些字段）。
        /// 读不出来就退回去只显示槽名。
        /// </summary>
        public static string DescribeSlot(string slot)
        {
            try
            {
                string path = Path.Combine(Root, slot, "gameinfo.json");
                if (!File.Exists(path))
                {
                    return slot;
                }

                string text = File.ReadAllText(path);

                string play = "";
                long gameTime = FindLong(text, "\"gameTime\":");
                if (gameTime > 0)
                {
                    play = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0:0.#} h", gameTime / 3600.0);
                }

                string when = "";
                long ticks = FindLong(text, "\"dateTicks\":");
                if (ticks > 0)
                {
                    try
                    {
                        DateTime dt = new DateTime(ticks);
                        when = dt.ToString("MM-dd");
                    }
                    catch { }
                }

                string extra = "";
                if (play.Length > 0 && when.Length > 0) extra = play + " · " + when;
                else if (play.Length > 0) extra = play;
                else if (when.Length > 0) extra = when;

                return extra.Length > 0 ? slot + "  ·  " + extra : slot;
            }
            catch
            {
                return slot;
            }
        }

        /// <summary>在 json 文本里找 "key":123 这种，把数字拿出来（找不到返回 0）。</summary>
        private static long FindLong(string text, string key)
        {
            int i = text.IndexOf(key, StringComparison.Ordinal);
            if (i < 0)
            {
                return 0;
            }

            int start = i + key.Length;
            while (start < text.Length && (text[start] == ' ' || text[start] == '\t'))
            {
                start++;
            }

            int end = start;
            while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '-'))
            {
                end++;
            }

            long v;
            if (end > start && long.TryParse(text.Substring(start, end - start), out v))
            {
                return v;
            }
            return 0;
        }

        /// <summary>
        /// 启动时清掉"临时房间存档"（bzm_*）。
        /// 玩家自己的 slot* 和另存出来的 saved_* 都不动。
        /// 返回删了几个。
        /// </summary>
        public static int CleanRoomSaves()
        {
            int count = 0;
            try
            {
                if (!Directory.Exists(Root))
                {
                    return 0;
                }
                string[] dirs = Directory.GetDirectories(Root, "bzm_*");
                for (int i = 0; i < dirs.Length; i++)
                {
                    try
                    {
                        string name = Path.GetFileName(dirs[i]);
                        if (name.StartsWith("bzm_p", StringComparison.Ordinal))
                        {
                            // Per-process world copies may belong to another
                            // game instance sharing SavedGames. Only remove
                            // abandoned copies after a full day.
                            DateTime written = Directory.GetLastWriteTimeUtc(dirs[i]);
                            if (DateTime.UtcNow - written < TimeSpan.FromHours(24))
                                continue;
                        }
                        Directory.Delete(dirs[i], true);
                        count++;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning("BZM: 清理临时存档失败 " + dirs[i] + ": " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 清理临时存档失败: " + e.Message);
            }
            return count;
        }

        public static string ProcessTempSlotName(string tag)
        {
            int pid = 0;
            try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; }
            catch { }
            return "bzm_p" + pid + "_" + tag;
        }

        /// <summary>
        /// 把房间的临时存档另存成一个**永久**存档（saved_&lt;房间id&gt;）。
        /// 玩家主动点"保存到本地"才会调这个。
        /// 返回新槽位名；失败返回 null。
        /// </summary>
        public static string SaveCopy(string roomId)
        {
            string from = NewSlotName(roomId);   // bzm_<房间id>

            List<string> paths;
            List<int> sizes;
            byte[] blob;
            if (!ReadSlot(from, out paths, out sizes, out blob))
            {
                return null;
            }

            // 固定写 saved_<房间id>，每次覆盖（不然存一次多一个副本，越堆越多）
            string name = "saved_" + roomId;
            return WriteSlot(name, paths, sizes, blob) ? name : null;
        }

        /// <summary>
        /// 一个存档目录的"指纹"：所有文件的 大小+修改时间 加起来。
        /// 用来判断游戏有没有往这个槽里保存过（保存会改写文件）。
        /// 没有这个槽就返回 0。
        /// </summary>
        public static long Fingerprint(string slot)
        {
            try
            {
                string dir = Path.Combine(Root, slot);
                if (!Directory.Exists(dir))
                {
                    return 0;
                }

                long sum = 0;
                string[] files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                for (int i = 0; i < files.Length; i++)
                {
                    FileInfo fi = new FileInfo(files[i]);
                    sum += fi.Length;
                    sum += fi.LastWriteTimeUtc.Ticks % 100000;
                }
                return sum == 0 ? 1 : sum;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// 房间对应的存档槽名。
        /// 固定用 bzm_&lt;房间id&gt; —— 同一个房间每次加入都会覆盖它，
        /// 这样你拿到的永远是房主那边的最新世界（不会堆一堆副本）。
        /// </summary>
        public static string NewSlotName(string roomId)
        {
            return "bzm_" + roomId;
        }

        // ---------------- base64url（不带 = 号）----------------
        // 普通 base64 里的 + / = 会被 URL 编码成 %2B %2F %3D（三倍长），
        // 换成 URL 安全的字母表就原样发过去了。

        public static string B64(byte[] data)
        {
            return Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        public static byte[] Gzip(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(ms, CompressionLevel.Optimal, true))
                {
                    gz.Write(data, 0, data.Length);
                }
                return ms.ToArray();
            }
        }

        public static byte[] Gunzip(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream(data))
            using (GZipStream gz = new GZipStream(ms, CompressionMode.Decompress))
            using (MemoryStream outMs = new MemoryStream())
            {
                gz.CopyTo(outMs);
                return outMs.ToArray();
            }
        }

        public static byte[] UnB64(string s)
        {
            string t = s.Replace('-', '+').Replace('_', '/');
            switch (t.Length % 4)
            {
                case 2: t += "=="; break;
                case 3: t += "="; break;
            }
            return Convert.FromBase64String(t);
        }
    }
}
