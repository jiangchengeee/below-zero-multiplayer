using System;
using System.Collections.Generic;
using System.IO;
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
        public const int ChunkSize = 4096;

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

        /// <summary>生成一个不会覆盖别人的存档名。</summary>
        public static string NewSlotName(string roomId)
        {
            string baseName = "bzm_" + roomId;
            string name = baseName;
            int n = 2;
            while (Directory.Exists(Path.Combine(Root, name)))
            {
                name = baseName + "_" + n;
                n++;
            }
            return name;
        }

        // ---------------- base64url（不带 = 号）----------------
        // 普通 base64 里的 + / = 会被 URL 编码成 %2B %2F %3D（三倍长），
        // 换成 URL 安全的字母表就原样发过去了。

        public static string B64(byte[] data)
        {
            return Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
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
