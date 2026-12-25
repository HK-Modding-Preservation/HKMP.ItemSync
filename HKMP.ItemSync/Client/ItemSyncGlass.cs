using UnityEngine;
using UnityEngine.UI;

namespace HkmpItemSync.UI
{
    internal static class ItemSyncGlass
    {
        private const int Size = 64;
        private static Sprite _panel;
        private static Sprite _control;

        internal static Color Ink => new Color32(247, 245, 238, 255);
        internal static Color Subtle => new Color32(188, 195, 207, 255);
        internal static Color Accent => new Color32(236, 206, 153, 255);
        internal static Color Paper => new Color32(19, 23, 32, 255);
        internal static Color Rule => new Color(Ink.r, Ink.g, Ink.b, 0.18f);
        internal static Color Ready => new Color32(139, 221, 191, 255);

        internal static void Apply(Image image, Color tint, bool panel = false)
        {
            if (panel && _panel == null) _panel = CreateSurface(12f, 0.985f);
            if (!panel && _control == null) _control = CreateSurface(5f, 1f);
            image.sprite = panel ? _panel : _control;
            image.type = Image.Type.Sliced;
            image.color = tint;
        }

        internal static void ApplyControl(Selectable selectable, Image image, bool recessed = false, bool primary = false)
        {
            Apply(image, Color.white);
            selectable.targetGraphic = image;
            selectable.transition = Selectable.Transition.ColorTint;
            var surface = Color.Lerp(Paper, Ink, recessed ? 0.055f : 0.105f);
            var normal = primary ? Accent : surface;
            var hover = Color.Lerp(normal, primary ? Ink : Accent, 0.18f);
            selectable.colors = new ColorBlock
            {
                normalColor = normal,
                highlightedColor = hover,
                pressedColor = Color.Lerp(normal, Ink, 0.28f),
                selectedColor = Color.Lerp(normal, primary ? Ink : Accent, 0.28f),
                disabledColor = Color.Lerp(normal, Paper, primary ? 0.20f : 0.70f),
                colorMultiplier = 1f,
                fadeDuration = 0f
            };
            image.canvasRenderer.SetColor(normal);
        }

        internal static void Release()
        {
            Release(ref _panel);
            Release(ref _control);
        }

        private static void Release(ref Sprite sprite)
        {
            if (sprite == null) return;
            Object.Destroy(sprite.texture);
            Object.Destroy(sprite);
            sprite = null;
        }

        private static Sprite CreateSurface(float radius, float opacity)
        {
            var pixels = new Color32[Size * Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var position = new Vector2(x + 0.5f, y + 0.5f);
                    var interior = Vector2.Max(Vector2.zero,
                        new Vector2(Mathf.Abs(position.x - 32f), Mathf.Abs(position.y - 32f)) - Vector2.one * (31f - radius));
                    var distance = interior.magnitude - radius;
                    var coverage = Mathf.Clamp01(0.5f - distance);
                    var tone = 0.96f + 0.04f * position.y / Size;
                    pixels[y * Size + x] = new Color(tone, tone, tone, coverage * opacity);
                }
            }

            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false)
            {
                name = "ItemSync glass",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            var border = Mathf.Ceil(radius + 3f);
            var sprite = Sprite.Create(texture, new Rect(0f, 0f, Size, Size), new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect, new Vector4(border, border, border, border));
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }
    }
}
