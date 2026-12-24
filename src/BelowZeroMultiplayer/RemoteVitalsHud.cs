using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 对方玩家头顶的 血 / 氧 / 食物 / 水 圆环（WorldSpace Canvas）。
    ///
    /// 仿 Nitrox 的 RemotePlayerVitals：直接克隆游戏自己的 uGUI_HealthBar / uGUI_OxygenBar /
    /// uGUI_FoodBar / uGUI_WaterBar —— 贴图、圆环样式和数字都是游戏原样的，
    /// 我们把原控制器组件删掉，自己往 uGUI_CircularBar.value 里写比例。
    /// </summary>
    public class RemoteVitalsHud : MonoBehaviour
    {
        private uGUI_CircularBar _healthBar, _oxygenBar, _foodBar, _waterBar;
        private TextMeshProUGUI _healthText, _oxygenText, _foodText, _waterText;
        private Canvas _canvas;

        private float _health, _maxHealth = 100f, _oxygen, _maxOxygen = 1f, _food, _water;
        private bool _has;

        // 食物最大 200、水最大 100（Survival 里的 clamp 值）
        private const float MaxFood = 200f;
        private const float MaxWater = 100f;

        public static RemoteVitalsHud Create(Transform parent)
        {
            try
            {
                uGUI ui = uGUI.main;
                if (ui == null) return null;

                uGUI_HealthBar oh = ui.GetComponentInChildren<uGUI_HealthBar>(true);
                uGUI_OxygenBar oo = ui.GetComponentInChildren<uGUI_OxygenBar>(true);
                uGUI_FoodBar of = ui.GetComponentInChildren<uGUI_FoodBar>(true);
                uGUI_WaterBar ow = ui.GetComponentInChildren<uGUI_WaterBar>(true);
                if (oh == null || oo == null || of == null || ow == null)
                {
                    Plugin.Log.LogWarning("BZM-VITALS 找不到游戏的 HUD 血/氧/食/水 条");
                    return null;
                }

                GameObject go = new GameObject("BZM_RemoteVitals");
                go.transform.SetParent(parent, false);
                go.transform.localPosition = Vector3.zero;
                go.transform.localRotation = Quaternion.identity;

                Canvas canvas = go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                CanvasScaler scaler = go.AddComponent<CanvasScaler>();
                scaler.dynamicPixelsPerUnit = 100;

                RemoteVitalsHud hud = go.AddComponent<RemoteVitalsHud>();
                hud._canvas = canvas;

                // 位置/大小照抄 Nitrox（2x2 摆在头顶）
                hud._healthBar = CloneBar(oh, go.transform, new Vector3(-0.05f, 0.33f, 0f), 0.0014f,
                    out hud._healthText, new Color(0.859f, 0.373f, 0.251f, 1f));
                hud._oxygenBar = CloneBar(oo, go.transform, new Vector3(0.05f, 0.33f, 0f), 0.0006f,
                    out hud._oxygenText, new Color(0.168f, 0.666f, 0.60f, 1f));
                hud._foodBar = CloneBar(of, go.transform, new Vector3(-0.05f, 0.255f, 0f), 0.0014f,
                    out hud._foodText, new Color(0.965f, 0.655f, 0.149f, 1f));
                hud._waterBar = CloneBar(ow, go.transform, new Vector3(0.05f, 0.255f, 0f), 0.0014f,
                    out hud._waterText, new Color(0.212f, 0.663f, 0.855f, 1f));

                return hud;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-VITALS 头顶状态条创建失败: " + e.Message);
                return null;
            }
        }

        private static uGUI_CircularBar CloneBar(MonoBehaviour original, Transform parent,
            Vector3 localPos, float scale, out TextMeshProUGUI text, Color color)
        {
            GameObject cloned = Instantiate(original.gameObject, parent, true);
            cloned.transform.localRotation = Quaternion.identity;
            cloned.transform.localPosition = localPos;
            cloned.transform.localScale = new Vector3(scale, scale, 1f);

            uGUI_CircularBar nb = cloned.GetComponentInChildren<uGUI_CircularBar>(true);
            uGUI_CircularBar ob = original.GetComponentInChildren<uGUI_CircularBar>(true);
            if (nb != null && ob != null)
            {
                nb.texture = ob.texture;
                nb.overlay = ob.overlay;
                nb.color = color;
            }

            text = cloned.GetComponentInChildren<TextMeshProUGUI>(true);
            if (text != null) text.enableCulling = true;

            DestroyDeep(cloned.transform, "PulseWave");
            DestroyDeep(cloned.transform, "PulseHalo");

            // 把游戏原来的控制器组件删掉（不然它会按本地玩家的数值写这个圆环）
            Component c = cloned.GetComponent(original.GetType());
            if (c != null) Destroy(c);

            cloned.SetActive(true);
            return nb;
        }

        private static void DestroyDeep(Transform root, string name)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].name == name)
                {
                    Destroy(all[i].gameObject);
                }
            }
        }

        public void SetValues(float health, float maxHealth, float oxygen, float maxOxygen, float food, float water)
        {
            _health = health;
            _maxHealth = maxHealth > 0.01f ? maxHealth : 100f;
            _oxygen = oxygen;
            _maxOxygen = maxOxygen > 0.01f ? maxOxygen : 1f;
            _food = food;
            _water = water;
            _has = true;
        }

        private static void SetBar(uGUI_CircularBar bar, TextMeshProUGUI text, float val, float max)
        {
            if (bar == null) return;
            bar.value = max > 0.001f ? Mathf.Clamp01(val / max) : 0f;
            if (text != null) text.text = Mathf.RoundToInt(val).ToString();
        }

        private void LateUpdate()
        {
            // Ctrl+R 房间页里可以开关头顶显示
            bool show = Plugin.ShowTeammateVitals;
            if (_canvas != null && _canvas.enabled != show) _canvas.enabled = show;
            if (!show) return;

            // 永远面向摄像机
            if (_canvas != null && Camera.main != null)
            {
                _canvas.transform.forward = Camera.main.transform.forward;
            }
            if (!_has) return;
            SetBar(_healthBar, _healthText, _health, _maxHealth);
            SetBar(_oxygenBar, _oxygenText, _oxygen, _maxOxygen);
            SetBar(_foodBar, _foodText, _food, MaxFood);
            SetBar(_waterBar, _waterText, _water, MaxWater);
        }
    }
}
