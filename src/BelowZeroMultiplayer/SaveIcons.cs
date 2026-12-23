using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 拿游戏自己存档列表里那几个黄色小图标。
    ///
    /// 来源：MainMenuLoadPanel 有个 saveInstance 模板（MainMenuLoadButton），
    /// 它的 saveIcons 下面挂着 SavedSeatruck / SavedSnowfox / SavedExo /
    /// SavedAlanInHead / SavedAlanInBody 这几个 Image。
    /// 直接把它们身上的 Sprite 拿来用，比我们自己画字好看得多。
    /// </summary>
    public static class SaveIcons
    {
        private static Dictionary<string, Sprite> _cache;
        private static bool _tried;

        public static Sprite Get(string key)
        {
            if (!_tried)
            {
                Build();
            }
            Sprite s;
            if (_cache != null && _cache.TryGetValue(key, out s))
            {
                return s;
            }
            return null;
        }

        private static void Build()
        {
            _tried = true;
            _cache = new Dictionary<string, Sprite>();

            try
            {
                MainMenuLoadPanel[] panels = Resources.FindObjectsOfTypeAll<MainMenuLoadPanel>();
                for (int i = 0; i < panels.Length; i++)
                {
                    MainMenuLoadPanel p = panels[i];
                    if (p == null || p.saveInstance == null)
                    {
                        continue;
                    }

                    MainMenuLoadButton lb = p.saveInstance.GetComponent<MainMenuLoadButton>();
                    if (lb == null || lb.saveIcons == null)
                    {
                        continue;
                    }

                    Transform root = lb.saveIcons.transform;
                    for (int c = 0; c < root.childCount; c++)
                    {
                        Transform child = root.GetChild(c);
                        Image img = child.GetComponent<Image>();
                        if (img != null && img.sprite != null)
                        {
                            _cache[child.name] = img.sprite;
                        }
                    }

                    Plugin.Log.LogInfo("BZM: 拿到 " + _cache.Count + " 个存档小图标");
                    break;
                }

                if (_cache.Count == 0)
                {
                    Plugin.Log.LogInfo("BZM: 没找到存档小图标（退回用文字）");
                }
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning("BZM: 读存档小图标失败: " + e.Message);
            }
        }
    }
}
