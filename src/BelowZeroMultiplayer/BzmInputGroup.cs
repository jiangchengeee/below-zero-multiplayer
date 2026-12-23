using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 我们界面的"输入组"（继承游戏自己的 uGUI_InputGroup）。
    ///
    /// 为什么要有这个类：
    ///
    /// 游戏的 FPSInputModule 判断"这次点击点中了谁"的时候是这样走的：
    ///
    ///     if (lastGroup == null || !lastGroup.Raycast(data, results))
    ///         eventSystem.RaycastAll(data, results);   // 连所有界面一起算
    ///
    /// 而基类 Raycast 的实现是：
    ///
    ///     BaseRaycaster r = GetComponentInChildren&lt;BaseRaycaster&gt;();   // 只看子物体
    ///     if (r != null &amp;&amp; r.IsActive()) { r.Raycast(...); return true; }
    ///     return false;
    ///
    /// 我们的 GraphicRaycaster 挂在 Canvas 根上（是面板的父物体），子物体里没有 →
    /// 基类返回 false → 退回 RaycastAll → 游戏自己的菜单 UI 也被一起算进来，
    /// 于是"点我们的按钮"会顺带点到游戏按钮（点了下创建房间就开了个新游戏）。
    ///
    /// 重写这个 virtual 方法：直接用自己的 raycaster。
    /// 这样只要我们接管了输入（Select 过），别人就收不到这次点击。
    /// </summary>
    public class BzmInputGroup : uGUI_InputGroup
    {
        /// <summary>我们 Canvas 上的那个 GraphicRaycaster。</summary>
        public BaseRaycaster Raycaster;

        public override bool Raycast(PointerEventData eventData, List<RaycastResult> raycastResults)
        {
            if (Raycaster != null && Raycaster.IsActive())
            {
                Raycaster.Raycast(eventData, raycastResults);
                return true;
            }
            return base.Raycast(eventData, raycastResults);
        }
    }
}
