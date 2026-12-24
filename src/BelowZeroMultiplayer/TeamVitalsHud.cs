using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 左上角的「队伍状态」面板（借鉴 Apex / PUBG 那种小队列表，不再挂头顶）。
    /// 每行：名字 + 5 个圆环 血 / 氧 / 食物 / 水 / 体温。
    /// 圆环直接克隆游戏自己的 HUD 条（uGUI_HealthBar / OxygenBar / FoodBar / WaterBar / BodyHeatMeter），
    /// 贴图、圆环样式和数字都是游戏原样的。
    /// </summary>
    public class TeamVitalsHud : MonoBehaviour
    {
        private const float PanelW = 430f;
        private const float RowH = 52f;

        private GameObject _panelGo;
        private RectTransform _panelRt;
        private readonly Dictionary<int, Row> _rows = new Dictionary<int, Row>();
        private readonly List<int> _order = new List<int>();
        private float _next;
        private readonly List<RectTransform> _pendingScale = new List<RectTransform>();
        private float _pendingSince;

        private uGUI_HealthBar _origHealth;
        private uGUI_OxygenBar _origOxygen;
        private uGUI_FoodBar _origFood;
        private uGUI_WaterBar _origWater;
        private uGUI_BodyHeatMeter _origTemp;

        private class Row
        {
            public int Id;
            public GameObject Go;
            public Text Name;
            public uGUI_CircularBar Hp, O2, Food, Water, Temp;
            public TextMeshProUGUI HpText, O2Text, FoodText, WaterText, TempText;
        }

        public static TeamVitalsHud Create()
        {
            GameObject go = new GameObject("BZM_TeamVitals");
            DontDestroyOnLoad(go);

            Canvas canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 15000;   // 低于大厅弹窗(30000)，高于游戏 HUD

            CanvasScaler sc = go.AddComponent<CanvasScaler>();
            sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            sc.referenceResolution = new Vector2(1920f, 1080f);
            sc.matchWidthOrHeight = 0.5f;

            TeamVitalsHud hud = go.AddComponent<TeamVitalsHud>();
            hud.Build();
            return hud;
        }

        private bool _origWarned;

        /// <summary>游戏 HUD 要等进游戏才有 → 延迟到用的时候再找（Build 时 uGUI.main 还是 null）。</summary>
        private bool EnsureOriginals()
        {
            if (_origHealth != null && _origOxygen != null && _origFood != null && _origWater != null && _origTemp != null)
                return true;
            try
            {
                uGUI ui = uGUI.main;
                if (ui != null)
                {
                    _origHealth = ui.GetComponentInChildren<uGUI_HealthBar>(true);
                    _origOxygen = ui.GetComponentInChildren<uGUI_OxygenBar>(true);
                    _origFood = ui.GetComponentInChildren<uGUI_FoodBar>(true);
                    _origWater = ui.GetComponentInChildren<uGUI_WaterBar>(true);
                    _origTemp = ui.GetComponentInChildren<uGUI_BodyHeatMeter>(true);
                }
            }
            catch (System.Exception e)
            {
                if (!_origWarned) { _origWarned = true; Plugin.Log.LogWarning("BZM-VITALS 取游戏 HUD 条失败: " + e.Message); }
                return false;
            }
            bool ok = _origHealth != null && _origOxygen != null && _origFood != null && _origWater != null && _origTemp != null;
            if (!ok && !_origWarned)
            {
                _origWarned = true;
                Plugin.Log.LogWarning("BZM-VITALS 找不到游戏 HUD 的 血/氧/食/水/体温 条（队伍面板暂时不显示）");
            }
            if (ok) Plugin.Log.LogInfo("BZM-VITALS 找到游戏 HUD 的 5 个条 → 队伍面板可用");
            return ok;
        }

        private void Build()
        {
            _panelGo = new GameObject("Panel");
            _panelGo.transform.SetParent(transform, false);
            _panelRt = _panelGo.AddComponent<RectTransform>();
            _panelRt.anchorMin = new Vector2(0f, 1f);
            _panelRt.anchorMax = new Vector2(0f, 1f);
            _panelRt.pivot = new Vector2(0f, 1f);
            _panelRt.anchoredPosition = new Vector2(24f, -24f);
            _panelRt.sizeDelta = new Vector2(PanelW, RowH);

            Image bg = _panelGo.AddComponent<Image>();
            bg.sprite = UiStyle.Rounded;
            bg.type = Image.Type.Sliced;
            bg.color = UiStyle.PanelBg;
            bg.raycastTarget = false;

            _panelGo.SetActive(false);
        }

        private void FixPendingScale()
        {
            if (_pendingScale.Count == 0) return;
            for (int i = _pendingScale.Count - 1; i >= 0; i--)
            {
                RectTransform rt = _pendingScale[i];
                if (rt == null) { _pendingScale.RemoveAt(i); continue; }
                float w = Mathf.Max(rt.rect.width, rt.rect.height);
                if (w > 1f)
                {
                    float k = 42f / w;
                    rt.localScale = new Vector3(k, k, 1f);
                    _pendingScale.RemoveAt(i);
                    Plugin.Log.LogInfo("BZM-VITALS 延迟缩放 " + rt.name + " w=" + w + " → " + k);
                }
                else if (Time.unscaledTime - _pendingSince > 1f)
                {
                    rt.localScale = new Vector3(0.3f, 0.3f, 1f);
                    _pendingScale.RemoveAt(i);
                    Plugin.Log.LogWarning("BZM-VITALS 量不到尺寸（" + rt.name + "）→ 用兜底缩放 0.3");
                }
            }
        }

        private void Update()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.25f;

            FixPendingScale();

            List<Plugin.VitalsEntry> entries = Plugin.GetVitalsEntries();
            bool show = entries.Count > 0 && EnsureOriginals() && Plugin.IsLobbyOpen;   // 只在 Ctrl+R 打开时显示
            if (_panelGo.activeSelf != show) _panelGo.SetActive(show);
            if (!show) return;

            bool changed = entries.Count != _order.Count;
            if (!changed)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].Id != _order[i]) { changed = true; break; }
                }
            }
            if (changed) Rebuild(entries);

            for (int i = 0; i < entries.Count; i++)
            {
                Row r;
                if (_rows.TryGetValue(entries[i].Id, out r)) UpdateRow(r, entries[i]);
            }
        }

        private void Rebuild(List<Plugin.VitalsEntry> entries)
        {
            foreach (KeyValuePair<int, Row> kv in _rows)
            {
                if (kv.Value.Go != null) Destroy(kv.Value.Go);
            }
            _rows.Clear();
            _order.Clear();

            for (int i = 0; i < entries.Count; i++)
            {
                _rows[entries[i].Id] = CreateRow(entries[i].Id, i, entries[i].Name);
                _order.Add(entries[i].Id);
            }
            _panelRt.sizeDelta = new Vector2(PanelW, 6f + entries.Count * RowH);
        }

        private static float BarX(int i)
        {
            return -39f + i * 52f;   // 面板中心坐标（row 宽 430）
        }

        private Row CreateRow(int id, int index, string name)
        {
            GameObject go = new GameObject("Row_" + id);
            go.transform.SetParent(_panelGo.transform, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(0f, -6f - index * RowH);
            rt.sizeDelta = new Vector2(PanelW, RowH);

            Row r = new Row();
            r.Id = id;
            r.Go = go;

            r.Name = LobbyUI.MakeText(go.transform, name, 19, TextAnchor.MiddleLeft,
                new Vector2(-135f, 0f), new Vector2(140f, 40f));
            r.Name.color = UiStyle.Text;

            r.Hp = CloneBar(_origHealth, go.transform, BarX(0), out r.HpText, new Color(0.859f, 0.373f, 0.251f, 1f));
            r.O2 = CloneBar(_origOxygen, go.transform, BarX(1), out r.O2Text, new Color(0.168f, 0.666f, 0.60f, 1f));
            r.Food = CloneBar(_origFood, go.transform, BarX(2), out r.FoodText, new Color(0.965f, 0.655f, 0.149f, 1f));
            r.Water = CloneBar(_origWater, go.transform, BarX(3), out r.WaterText, new Color(0.212f, 0.663f, 0.855f, 1f));
            r.Temp = CloneBar(_origTemp, go.transform, BarX(4), out r.TempText, Color.white);

            return r;
        }

        private uGUI_CircularBar CloneBar(MonoBehaviour original, Transform parent, float x,
            out TextMeshProUGUI text, Color color)
        {
            text = null;
            if (original == null) return null;

            GameObject cloned = Instantiate(original.gameObject, parent, false);
            RectTransform rt = cloned.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.anchoredPosition = new Vector2(x, 0f);

                // 缩放要量**原来那个（已经布局好的）**条的 rect —— 刚 Instantiate 的
                // clone rect 还没算出来（可能是 0），所以上次缩放到 42 没生效、全叠一起了。
                RectTransform ort = original.GetComponent<RectTransform>();
                float w = ort != null ? Mathf.Max(ort.rect.width, ort.rect.height) : 0f;
                if (w <= 1f) w = Mathf.Max(rt.rect.width, rt.rect.height);
                if (w > 1f)
                {
                    float k = 42f / w;
                    rt.localScale = new Vector3(k, k, 1f);
                    Plugin.Log.LogInfo("BZM-VITALS " + original.name + " 原宽=" + w + " → scale=" + k);
                }
                else
                {
                    // 量不到尺寸（还没布局）→ 下一帧再量；量不到就用 0.3 兜底
                    if (_pendingScale.Count == 0) _pendingSince = Time.unscaledTime;
                    _pendingScale.Add(rt);
                    Plugin.Log.LogInfo("BZM-VITALS " + original.name + " rect 量不到（原矩形="
                        + (ort != null ? ort.rect.width + "x" + ort.rect.height : "null") + "）→ 等下一帧");
                }
            }

            uGUI_CircularBar nb = cloned.GetComponentInChildren<uGUI_CircularBar>(true);
            uGUI_CircularBar ob = original.GetComponentInChildren<uGUI_CircularBar>(true);
            if (nb != null && ob != null)
            {
                nb.texture = ob.texture;
                nb.overlay = ob.overlay;
                if (color != Color.white) nb.color = color;
            }

            text = cloned.GetComponentInChildren<TextMeshProUGUI>(true);
            if (text != null) text.enableCulling = true;

            DestroyDeep(cloned.transform, "PulseWave");
            DestroyDeep(cloned.transform, "PulseHalo");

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
                if (all[i] != null && all[i].name == name) Destroy(all[i].gameObject);
            }
        }

        private static void UpdateRow(Row r, Plugin.VitalsEntry e)
        {
            if (r.Name != null) r.Name.text = e.Name;
            SetBar(r.Hp, r.HpText, e.Health, e.MaxHealth);
            SetBar(r.O2, r.O2Text, e.Oxygen, e.MaxOxygen);
            SetBar(r.Food, r.FoodText, e.Food, 200f);
            SetBar(r.Water, r.WaterText, e.Water, 100f);
            SetBar(r.Temp, r.TempText, e.Temp, e.MaxTemp > 0.01f ? e.MaxTemp : 100f);
        }

        private static void SetBar(uGUI_CircularBar bar, TextMeshProUGUI text, float val, float max)
        {
            if (bar != null) bar.value = max > 0.001f ? Mathf.Clamp01(val / max) : 0f;
            if (text != null) text.text = Mathf.RoundToInt(val).ToString();
        }
    }
}
