using UnityEngine;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>按钮的几种样式。</summary>
    public enum BtnKind { Normal, Primary, Danger }

    /// <summary>
    /// 界面风格：一套颜色 + 两张运行时生成的圆角图（填充用的、描边用的）。
    ///
    /// 配色照着游戏自己的界面走 —— 深青底 + 亮青强调，看着不突兀。
    /// 圆角图是代码画的（Texture2D → Sprite），这样不用额外带图片资源。
    /// </summary>
    public static class UiStyle
    {
        // ---- 颜色 ----
        public static readonly Color PanelBg = new Color(0.043f, 0.094f, 0.114f, 0.94f);   // 面板底
        public static readonly Color FieldBg = new Color(0.024f, 0.055f, 0.069f, 0.96f);   // 输入框底
        public static readonly Color Border = new Color(0.259f, 0.749f, 0.729f, 0.45f);    // 描边
        public static readonly Color Accent = new Color(0.290f, 0.839f, 0.808f, 1f);       // 亮青
        public static readonly Color Text = new Color(0.882f, 0.965f, 0.957f, 1f);         // 正文
        public static readonly Color TextDim = new Color(0.514f, 0.667f, 0.678f, 1f);      // 次要文字
        public static readonly Color Warn = new Color(1f, 0.84f, 0.44f, 1f);               // 提示（琥珀）
        public static readonly Color OnAccent = new Color(0.027f, 0.106f, 0.118f, 1f);     // 亮青底上的字

        public static readonly Color Btn = new Color(0.086f, 0.204f, 0.231f, 0.96f);       // 普通按钮
        public static readonly Color Danger = new Color(0.478f, 0.176f, 0.176f, 0.96f);    // 危险按钮（解散）
        public static readonly Color Surface = new Color(0.063f, 0.137f, 0.161f, 0.96f);
        public static readonly Color SurfaceRaised = new Color(0.082f, 0.180f, 0.204f, 0.98f);
        public static readonly Color Success = new Color(0.392f, 0.843f, 0.616f, 1f);
        public static readonly Color DangerSoft = new Color(1f, 0.51f, 0.51f, 1f);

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
