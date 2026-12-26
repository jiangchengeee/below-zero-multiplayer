using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>按钮的几种样式。</summary>
    public enum BtnKind { Normal, Primary, Danger }

    /// <summary>
    /// 界面风格：一套颜色 + 两张运行时生成的圆角图（填充用的、描边用的）。
    ///
    /// 配色采用深海蓝半透明底 + 暖金强调，保持游戏内嵌感又更精致。
    /// 圆角图是代码画的（Texture2D → Sprite），这样不用额外带图片资源。
    /// </summary>
    public static class UiStyle
    {
        // ---- 颜色 ----
        public static readonly Color PanelBg = new Color(0.025f, 0.043f, 0.072f, 0.96f);
        public static readonly Color FieldBg = new Color(0.035f, 0.060f, 0.095f, 0.98f);
        public static readonly Color Border = new Color(0.85f, 0.72f, 0.45f, 0.38f);
        public static readonly Color Accent = new Color(0.94f, 0.78f, 0.48f, 1f);
        public static readonly Color Text = new Color(0.95f, 0.96f, 0.99f, 1f);
        public static readonly Color TextDim = new Color(0.66f, 0.72f, 0.82f, 1f);
        public static readonly Color Warn = new Color(1f, 0.76f, 0.40f, 1f);
        public static readonly Color OnAccent = new Color(0.10f, 0.075f, 0.035f, 1f);

        public static readonly Color Btn = new Color(0.085f, 0.12f, 0.18f, 0.96f);
        public static readonly Color Danger = new Color(0.45f, 0.16f, 0.22f, 0.96f);
        public static readonly Color Surface = new Color(0.05f, 0.08f, 0.12f, 0.94f);
        public static readonly Color SurfaceRaised = new Color(0.075f, 0.11f, 0.16f, 0.98f);
        public static readonly Color Success = new Color(0.42f, 0.85f, 0.68f, 1f);
        public static readonly Color DangerSoft = new Color(1f, 0.52f, 0.55f, 1f);

        // ---- 圆角图 ----
        private static Sprite _rounded;
        private static Sprite _outline;

        /// <summary>圆角矩形（填充）。</summary>
        public static Sprite Rounded
        {
            get
            {
                if (_rounded == null)
                {
                    _rounded = Build(64, 14, 0);
                }
                return _rounded;
            }
        }

        /// <summary>圆角矩形（描边，2px）。</summary>
        public static Sprite Outline
        {
            get
            {
                if (_outline == null)
                {
                    _outline = Build(64, 14, 2);
                }
                return _outline;
            }
        }

        private static Sprite Build(int size, int radius, int thickness)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;

            Color32[] px = new Color32[size * size];

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float fx = x + 0.5f;
                    float fy = y + 0.5f;

                    // 到"圆角矩形"边界的距离：先夹住圆心，再算距离
                    float cx = Mathf.Clamp(fx, radius, size - radius);
                    float cy = Mathf.Clamp(fy, radius, size - radius);
                    float dx = fx - cx;
                    float dy = fy - cy;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);

                    float edge = radius - d;      // >0 在内部
                    float alpha;

                    if (thickness <= 0)
                    {
                        alpha = Mathf.Clamp01(edge + 0.5f);
                    }
                    else
                    {
                        alpha = Mathf.Clamp01(edge + 0.5f) * Mathf.Clamp01(thickness - edge + 0.5f);
                    }

                    px[y * size + x] = new Color32(255, 255, 255, (byte)(alpha * 255f));
                }
            }

            tex.SetPixels32(px);
            tex.Apply();

            // 九宫格边框：圆角那部分不拉伸
            Vector4 border = new Vector4(radius + 2, radius + 2, radius + 2, radius + 2);
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect, border);
        }

        /// <summary>给 Image 套上圆角样式。</summary>
        public static Image Style(Image img, Color color, bool outlineOnly = false)
        {
            img.sprite = outlineOnly ? Outline : Rounded;
            img.type = Image.Type.Sliced;
            img.color = color;
            return img;
        }
    }
}
