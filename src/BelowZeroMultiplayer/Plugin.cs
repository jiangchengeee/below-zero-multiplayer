using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// Below Zero Multiplayer —— 联机 mod 的入口。
    /// M0：确认插件被 BepInEx 加载（日志里打一行字）。
    /// M1：每秒打印一次自己的世界坐标（证明能读到游戏运行时数据）。
    /// </summary>
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class Plugin : BaseUnityPlugin
    {
        /// <summary>给别的类用的日志器。</summary>
        internal static ManualLogSource Log;

        private float _timer;

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo("BZM: Hello from Below Zero multiplayer!");
        }

        private void Update()
        {
            // 每秒打一次，别刷屏
            _timer += Time.deltaTime;
            if (_timer < 1f)
            {
                return;
            }
            _timer = 0f;

            // Player.main 是游戏里的“当前玩家”（静态字段，主菜单时是 null）
            Player player = Player.main;
            if (player == null)
            {
                return;
            }

            // Living : MonoBehaviour → transform.position 就是玩家在世界里的位置
            Vector3 pos = player.transform.position;
            Log.LogInfo($"BZM: pos = ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})");
        }
    }

    /// <summary>插件基本信息（BepInEx 用它们来识别你的 mod）。</summary>
    internal static class PluginInfo
    {
        public const string GUID = "com.jiangchengeee.bzm";
        public const string Name = "Below Zero Multiplayer";
        public const string Version = "0.0.1";
    }
}
