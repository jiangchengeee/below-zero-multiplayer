using System;
using System.Collections;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 程序化载入一个存档（等价于在主菜单点那个存档）。
    ///
    /// 游戏自己的入口是 uGUI_MainMenu.LoadGameAsync（public）：
    ///
    ///     LoadGameAsync(saveGame, sessionId, changeSet, gameModePresetId, gameOptions, storyVersion)
    ///     └─ SaveLoadManager.main.SetCurrentSlot(slot) → LoadAsync() → MainSceneLoading.Launch()
    ///
    /// 两个注意点：
    ///  - 只能在主菜单（Player.main == null）调用，游戏里调会乱套
    ///  - 刚下载的存档不在 SaveLoadManager 的缓存里 → GetGameInfo 返回 null，
    ///    所以要退回去自己读 gameinfo.json（GameInfo.LoadFromBytes）
    /// </summary>
    public static class SaveLoader
    {
        /// <summary>
        /// 开一个新游戏（等价于主菜单点"新游戏"，用默认难度）。
        /// 入口是 uGUI_MainMenu.StartNewGameAsync —— private，只能反射调。
        /// </summary>
        public static bool StartNewGame()
        {
            try
            {
                if (Player.main != null)
                {
                    return false;
                }

                uGUI_MainMenu menu = uGUI_MainMenu.main;
                if (menu == null)
                {
                    Plugin.Log.LogWarning("BZM: 找不到主菜单，开不了新游戏");
                    return false;
                }

                MethodInfo mi = typeof(uGUI_MainMenu).GetMethod("StartNewGameAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi == null)
                {
                    Plugin.Log.LogWarning("BZM: 找不到 StartNewGameAsync");
                    return false;
                }

                mi.Invoke(menu, new object[] { GameModeManager.defaultGameModePresetId, null });
                Plugin.Log.LogInfo("BZM: 开始新游戏（难度 " + GameModeManager.defaultGameModePresetId + "）");
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 开新游戏失败: " + e.Message);
                return false;
            }
        }

        /// <summary>Run the same save coroutine as the in-game Save button.</summary>
        public static bool SaveCurrentGame()
        {
            try
            {
                if (Player.main == null || WaitScreen.IsWaiting || IngameMenu.main == null)
                    return false;
                MethodInfo method = typeof(IngameMenu).GetMethod("SaveGameAsync",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (method == null)
                {
                    Plugin.Log.LogWarning("BZM: 找不到 IngameMenu.SaveGameAsync");
                    return false;
                }
                IEnumerator routine = method.Invoke(IngameMenu.main, null) as IEnumerator;
                if (routine == null) return false;
                UWE.CoroutineHost.StartCoroutine(routine);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 触发新游戏首次保存失败: " + e.Message);
                return false;
            }
        }

        /// <summary>载入某个存档。成功返回 true（异步，真正进游戏要等几秒）。</summary>
        public static bool Load(string slot)
        {
            if (string.IsNullOrEmpty(slot))
            {
                return false;
            }

            try
            {
                if (Player.main != null)
                {
                    Plugin.Log.LogWarning("BZM: 已经在游戏里了，不再自动载入存档");
                    return false;
                }

                uGUI_MainMenu menu = uGUI_MainMenu.main;
                if (menu == null)
                {
                    Plugin.Log.LogWarning("BZM: 找不到主菜单（uGUI_MainMenu.main 是 null）");
                    return false;
                }

                SaveLoadManager.GameInfo info = null;
                if (SaveLoadManager.main != null)
                {
                    info = SaveLoadManager.main.GetGameInfo(slot);
                }

                if (info == null)
                {
                    // 新下载的存档：游戏还没扫描到它，自己从 gameinfo.json 读
                    string dir = Path.Combine(SaveFiles.Root, slot);
                    string jsonPath = Path.Combine(dir, "gameinfo.json");
                    if (!File.Exists(jsonPath))
                    {
                        Plugin.Log.LogWarning("BZM: 这个存档没有 gameinfo.json: " + slot);
                        return false;
                    }

                    byte[] json = File.ReadAllBytes(jsonPath);
                    string shotPath = Path.Combine(dir, "screenshot.jpg");
                    byte[] shot = File.Exists(shotPath) ? File.ReadAllBytes(shotPath) : null;

                    info = SaveLoadManager.GameInfo.LoadFromBytes(json, shot);
                }

                if (info == null)
                {
                    Plugin.Log.LogWarning("BZM: 读不出存档信息: " + slot);
                    return false;
                }

                Plugin.Log.LogInfo("BZM: 自动载入存档 " + slot + "（session=" + info.session + "）");

                // 必须用游戏的 CoroutineHost 来跑（DontDestroyOnLoad 的辅助对象），
                // 不能用 menu.StartCoroutine：
                //   menu 是主菜单对象，载入存档的中途场景一切换就被销毁 →
                //   协程断掉 → 游戏卡在"载入完了但没做完"的状态（黑屏/卡住）。
                UWE.CoroutineHost.StartCoroutine(menu.LoadGameAsync(
                    slot,
                    info.session,
                    info.changeSet,
                    info.gameModePresetId,
                    info.gameOptions,
                    info.storyVersion));
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 自动载入存档失败: " + e.Message);
                return false;
            }
        }

        /// <summary>Run the game's own "quit to main menu" coroutine.</summary>
        public static bool QuitToMainMenu()
        {
            try
            {
                if (Player.main == null) return false;
                IEnumerator routine = IngameMenu.QuitToMainMenuAsync();
                if (routine != null) UWE.CoroutineHost.StartCoroutine(routine);
                Plugin.Log.LogInfo("BZM: 已触发返回主菜单");
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM: 返回主菜单失败: " + e.Message);
                return false;
            }
        }
    }
}
