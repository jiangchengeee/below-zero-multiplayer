using System;
using System.Collections.Generic;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 界面文字的多语言：跟着游戏当前语言走
    /// （Language.main.GetCurrentLanguage() → "Chinese (Simplified)" / "French" / ...）。
    ///   - 简体中文：用 Loc.T 第一参数（我们手写的）
    ///   - 其他语言（含繁体中文）：查 LocData.All（英文 → 译文）
    ///   - 找不到就用英文原文
    /// 用法: Loc.T("中文", "English")。
    /// </summary>
    public static class Loc
    {
        public static string CurrentLanguage
        {
            get
            {
                try
                {
                    Language lang = Language.main;
                    if (lang == null) return "English";
                    string cur = lang.GetCurrentLanguage();
                    return string.IsNullOrEmpty(cur) ? "English" : cur;
                }
                catch { return "English"; }
            }
        }

        public static string T(string zh, string en)
        {
            if (CurrentLanguage == "Chinese (Simplified)") return zh;
            string t = Lookup(CurrentLanguage, en);
            return t ?? en;
        }

        private static string Lookup(string lang, string en)
        {
            Dictionary<string, string> map;
            if (!LocData.All.TryGetValue(lang, out map)) return null;
            string t;
            if (map.TryGetValue(en, out t) && !string.IsNullOrEmpty(t)) return t;
            return null;
        }

        // ---- 服务器发来的话 ----
        // 服务器不知道客户端是什么语言，所以它统一发英文；
        // 简体中文在这里用手写的表翻回去，其他语言查 LocData。
        private static readonly Dictionary<string, string> ServerZh = new Dictionary<string, string>
        {
            { "You are already in a room", "你已经在房间里了" },
            { "Max players must be a number", "人数上限不是数字" },
            { "Max players must be 2-4", "人数上限只能是 2~4" },
            { "Only the host can approve", "只有房主能批准" },
            { "Only the host can reject", "只有房主能拒绝" },
            { "The host rejected your request", "房主拒绝了你的申请" },
            { "You are not in a room", "你不在房间里" },
            { "Only the host can dissolve the room", "只有房主能解散房间" },
            { "You are not in a room, cannot chat", "你不在房间里，没法聊天" },
            { "Save file is too large to transfer", "存档太大，传不了" },
            { "Save size mismatch, upload failed", "存档大小对不上，上传失败" },
            { "The host has not finished uploading the save", "房主还没上传完存档" },
            { "Room is full", "房间人数已满" },
            { "Room ID is already in use", "房间 id 已经被占用" },
            { "Room ID cannot be empty", "房间 id 不能为空" },
            { "The host left; the room was dissolved", "房主离开了，房间已解散" },
            { "You are not in this room", "不在这个房间里" },
            { "No such request", "没有这个申请" },
            { "Unnamed player", "无名玩家" },
            { "disconnected", "掉线了" },
            { "left the room", "离开了房间" },
            { "the host dissolved the room", "房主解散了房间" },
            { "No such room: ", "没有这个房间: " },
            { " has disconnected", " 已经掉线了" },
        };

        public static string Server(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string cur = CurrentLanguage;

            if (cur == "Chinese (Simplified)")
            {
                string z;
                if (ServerZh.TryGetValue(s, out z)) return z;
                return ServerPattern(s, cur) ?? s;
            }

            string t = Lookup(cur, s);
            if (t != null) return t;
            return ServerPattern(s, cur) ?? s;
        }

        public static string ServerError(NetMessage msg)
        {
            string code = msg.Arg(0);
            string detail = msg.Arg(1);
            switch (code)
            {
                case "protocol_invalid":
                    return T("客户端与服务器的消息格式不兼容",
                        "The client and server sent incompatible message data");
                case "already_in_room":
                    return T("你已经在房间里了", "You are already in a room");
                case "room_max_players_invalid":
                    return T("人数上限不是数字", "Max players must be a number");
                case "room_max_players_range":
                    return T("人数上限只能是 2~4", "Max players must be 2-4");
                case "room_full":
                    return T("房间人数已满", "The room is full");
                case "room_id_in_use":
                    return T("房间 ID 已被占用", "That room ID is already in use");
                case "room_id_empty":
                    return T("房间 ID 不能为空", "The room ID cannot be empty");
                case "room_not_found":
                    return T("没有这个房间：", "No such room: ") + detail;
                case "room_host_required":
                    return T("只有房主可以执行此操作", "Only the host can do that");
                case "room_request_not_found":
                    return T("没有这个加入申请", "That join request no longer exists");
                case "room_applicant_disconnected":
                    return detail + T(" 已经掉线了", " has disconnected");
                case "room_join_rejected":
                    return T("房主拒绝了你的申请", "The host rejected your request");
                case "room_not_joined":
                    return T("你不在房间里", "You are not in a room");
                case "room_create_failed":
                    return T("创建房间失败", "Could not create the room");
                case "room_action_failed":
                    return T("房间操作失败，请刷新后重试", "The room action failed; refresh and try again");
                case "save_too_large":
                    return T("存档太大，无法传输", "The save is too large to transfer");
                case "save_size_mismatch":
                    return T("存档大小不一致，上传失败", "Save size mismatch; upload failed");
                case "save_not_ready":
                    return T("房主还没有上传完存档", "The host has not finished uploading the save");
                default:
                    return T("服务器错误：", "Server error: ") + code;
            }
        }

        // "No such room: XXX" / "XXX has disconnected" 这类带动态部分的消息
        private static string ServerPattern(string s, string cur)
        {
            Func<string, string> look = key =>
            {
                if (cur == "Chinese (Simplified)")
                {
                    string z;
                    return ServerZh.TryGetValue(key, out z) ? z : null;
                }
                return Lookup(cur, key);
            };

            const string noRoom = "No such room: ";
            if (s.StartsWith(noRoom, StringComparison.Ordinal))
            {
                string p = look(noRoom);
                if (p != null) return p + s.Substring(noRoom.Length);
            }
            const string gone = " has disconnected";
            if (s.EndsWith(gone, StringComparison.Ordinal))
            {
                string suf = look(gone);
                if (suf != null) return s.Substring(0, s.Length - gone.Length) + suf;
            }
            return null;
        }
    }
}
