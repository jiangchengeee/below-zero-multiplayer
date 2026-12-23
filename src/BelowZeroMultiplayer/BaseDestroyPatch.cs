using HarmonyLib;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 基地被拆空时，游戏会调用 Base.DestroyIfEmpty() → OnPreDestroy() → Destroy(gameObject)。
    /// 对象没了我们也看不到「变空」这件事（轮询只会发现少了一个 Base）→ 得在这里抓一下，
    /// 告诉对面「这个基地没了」（否则对面那个 Base 永远留着）。
    /// </summary>
    [HarmonyPatch(typeof(Base), "OnPreDestroy")]
    public static class BasePreDestroyPatch
    {
        static void Postfix(Base __instance)
        {
            try
            {
                if (__instance == null) return;
                UniqueIdentifier ui = __instance.GetComponent<UniqueIdentifier>();
                if (ui != null && !string.IsNullOrEmpty(ui.Id))
                {
                    Plugin.BaseGoneQueue.Enqueue(ui.Id);
                }
            }
            catch { }
        }
    }
}
