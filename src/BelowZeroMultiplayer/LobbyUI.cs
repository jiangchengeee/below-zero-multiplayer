using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 大厅 / 房间的弹窗界面。
    ///
    /// 用 UGUI（Canvas + Image + Text + Button）画，不是 IMGUI（OnGUI 那个又丑又慢）。
    ///
    /// 这个 GameObject 由 Plugin 创建并 DontDestroyOnLoad，
    /// 所以"主菜单 → 进入存档"切场景时它不会被销毁。
    /// </summary>
    public class LobbyUI : MonoBehaviour
    {
        // 界面的逻辑分辨率。CanvasScaler 会根据实际屏幕大小缩放。
        private const float RefWidth = 1920f;
        private const float RefHeight = 1080f;

        private GameObject _panel;      // 弹窗本体（半透明黑色那块）
        private Text _title;
        private bool _isOpen;

        public bool IsOpen { get { return _isOpen; } }

        // ---------------- 中文字体 ----------------
        // UGUI 默认字体不含中文，直接显示会变成"豆腐块"（口口口）。
        // 用系统字体：macOS 是 PingFang SC，Windows 是微软雅黑。
        private static Font _font;

        public static Font UiFont
        {
            get
            {
                if (_font != null)
                {
                    return _font;
                }

                _font = Font.CreateDynamicFontFromOSFont(new[]
                {
                    "PingFang SC",          // macOS
                    "Hiragino Sans GB",     // macOS 备选
                    "Microsoft YaHei",      // Windows
                    "SimHei",               // Windows 备选
                    "Arial Unicode MS"
                }, 24);

                if (_font == null)
                {
                    // 最后兜底：Unity 内置字体（没有中文，但至少不崩）
                    _font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                }

                return _font;
            }
        }

        // ---------------- 生命周期 ----------------

        private void Awake()
        {
            BuildCanvas();
            BuildPanel();
            SetOpen(false);
        }

        private void BuildCanvas()
        {
            Canvas canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;      // 要盖在游戏自己的 UI 上面

            CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(RefWidth, RefHeight);
            scaler.matchWidthOrHeight = 0.5f;  // 宽高各让一半，比例变化时不至于太歪

            gameObject.AddComponent<GraphicRaycaster>();   // 没有它按钮点不动

            // 点击需要 EventSystem。场景里已经有了就复用，没有就自己建一个。
            if (EventSystem.current == null)
            {
                GameObject es = new GameObject("BZM_EventSystem");
                es.AddComponent<EventSystem>();
                es.AddComponent<StandaloneInputModule>();
                DontDestroyOnLoad(es);
            }
        }

        private void BuildPanel()
        {
            _panel = new GameObject("Panel");
            _panel.transform.SetParent(transform, false);

            RectTransform rt = _panel.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = new Vector2(1000f, 640f);

            Image bg = _panel.AddComponent<Image>();
            bg.color = new Color(0f, 0f, 0f, 0.78f);   // 半透明黑

            _title = MakeText(_panel.transform, "大厅", 40, TextAnchor.MiddleCenter,
                new Vector2(0f, 268f), new Vector2(900f, 60f));
        }

        // ---------------- 开 / 关 ----------------

        public void Toggle()
        {
            SetOpen(!_isOpen);
        }

        public void SetOpen(bool open)
        {
            _panel.SetActive(open);
            _isOpen = open;

            if (open)
            {
                // 弹窗要能点，鼠标就不能被游戏锁在屏幕中间
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else if (Player.main != null)
            {
                // 关掉时，如果人在游戏里，就把鼠标还回去（主菜单本来就要可见）
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
        }

        // ---------------- 造界面用的小工具 ----------------

        /// <summary>在 parent 下面造一个文字节点。</summary>
        public static Text MakeText(Transform parent, string text, int fontSize,
            TextAnchor align, Vector2 anchoredPos, Vector2 size)
        {
            GameObject go = new GameObject("Text");
            go.transform.SetParent(parent, false);

            Text t = go.AddComponent<Text>();
            t.font = UiFont;
            t.fontSize = fontSize;
            t.color = Color.white;
            t.alignment = align;
            t.text = text;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            return t;
        }
    }
}
