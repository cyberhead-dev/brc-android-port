using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Procedural anti-aliased UI sprites for the Android touch overlay and its
	/// settings modal (APK-only; zero external PNGs or AssetBundle dependencies).
	///
	/// The sprites are white alpha masks tinted per-<see cref="UnityEngine.UI.Image"/>
	/// via <c>Image.color</c>; they are generated once on first use and cached
	/// until <see cref="DestroyAll"/> is called on teardown.
	///
	/// Palette: dark charcoal translucent fills with vibrant BRC-inspired
	/// accent rings (cyber-yellow jump, cyan boost, orange slide, lime / magenta
	/// / gold tricks, spray-green spray).
	/// </summary>
	public static class AndroidTouchSprites
	{
		private const int CircleSize = 128;
		private const int RingSize = 256;
		private const int PillSize = 64;
		private const int PillCornerRadius = 22;
		private const int PillBorder = 22;

		// BRC-inspired high-contrast palette.
		public static readonly Color Charcoal = new Color(0.055f, 0.065f, 0.085f, 0.92f);
		public static readonly Color CharcoalSoft = new Color(0.09f, 0.105f, 0.135f, 0.82f);
		public static readonly Color PanelDark = new Color(0.045f, 0.053f, 0.072f, 0.97f);
		public static readonly Color AccentYellow = new Color(1.0f, 0.831f, 0.0f, 1f);       // #FFD400 Jump
		public static readonly Color AccentCyan = new Color(0.098f, 0.89f, 0.89f, 1f);       // #19E3E3 Boost
		public static readonly Color AccentOrange = new Color(1.0f, 0.478f, 0.102f, 1f);     // #FF7A1A Slide
		public static readonly Color AccentLime = new Color(0.612f, 1.0f, 0.18f, 1f);        // #9CFF2E Trick 1
		public static readonly Color AccentMagenta = new Color(1.0f, 0.243f, 0.784f, 1f);    // #FF3EC8 Trick 2
		public static readonly Color AccentGold = new Color(1.0f, 0.69f, 0.0f, 1f);          // #FFB000 Trick 3
		public static readonly Color AccentGreen = new Color(0.18f, 0.902f, 0.42f, 1f);      // #2EE66B Spray
		public static readonly Color AccentWhite = new Color(0.92f, 0.95f, 1.0f, 1f);
		public static readonly Color AccentBlue = new Color(0.31f, 0.72f, 1.0f, 1f);

		private static Sprite circleFilled;
		private static Sprite circleRing;
		private static Sprite roundedPill;
		private static Texture2D circleFilledTex;
		private static Texture2D circleRingTex;
		private static Texture2D roundedPillTex;

		/// <summary>Soft anti-aliased filled disc (thumb knob, button fill).</summary>
		public static Sprite CircleFilled
		{
			get
			{
				if (circleFilled == null)
				{
					circleFilledTex = BuildCircleTexture(CircleSize, filled: true);
					circleFilled = Sprite.Create(circleFilledTex,
						new Rect(0f, 0f, CircleSize, CircleSize),
						new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
					circleFilled.name = "BRC_TouchCircleFilled";
				}
				return circleFilled;
			}
		}

		/// <summary>Crisp anti-aliased outer ring (virtual stick base, accents).</summary>
		public static Sprite CircleRing
		{
			get
			{
				if (circleRing == null)
				{
					circleRingTex = BuildCircleTexture(RingSize, filled: false);
					circleRing = Sprite.Create(circleRingTex,
						new Rect(0f, 0f, RingSize, RingSize),
						new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
					circleRing.name = "BRC_TouchCircleRing";
				}
				return circleRing;
			}
		}

		/// <summary>9-sliced rounded pill (utility buttons, rows, panel).</summary>
		public static Sprite RoundedPill
		{
			get
			{
				if (roundedPill == null)
				{
					roundedPillTex = BuildRoundedPillTexture();
					roundedPill = Sprite.Create(roundedPillTex,
						new Rect(0f, 0f, PillSize, PillSize),
						new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect,
						new Vector4(PillBorder, PillBorder, PillBorder, PillBorder));
					roundedPill.name = "BRC_TouchRoundedPill";
				}
				return roundedPill;
			}
		}

		/// <summary>Destroy every cached runtime texture/sprite (teardown only).</summary>
		public static void DestroyAll()
		{
			DestroySprite(ref circleFilled);
			DestroySprite(ref circleRing);
			DestroySprite(ref roundedPill);
			DestroyTexture(ref circleFilledTex);
			DestroyTexture(ref circleRingTex);
			DestroyTexture(ref roundedPillTex);
		}

		private static void DestroySprite(ref Sprite sprite)
		{
			if (sprite != null)
			{
				if (Application.isPlaying)
				{
					Object.Destroy(sprite);
				}
				else
				{
					Object.DestroyImmediate(sprite);
				}
				sprite = null;
			}
		}

		private static void DestroyTexture(ref Texture2D texture)
		{
			if (texture != null)
			{
				if (Application.isPlaying)
				{
					Object.Destroy(texture);
				}
				else
				{
					Object.DestroyImmediate(texture);
				}
				texture = null;
			}
		}

		private static Texture2D BuildCircleTexture(int size, bool filled)
		{
			Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
			texture.name = filled ? "BRC_TouchCircleFilledTex" : "BRC_TouchCircleRingTex";
			texture.wrapMode = TextureWrapMode.Clamp;
			texture.filterMode = FilterMode.Bilinear;
			texture.hideFlags = HideFlags.HideAndDontSave;

			Color32[] pixels = new Color32[size * size];
			float half = size * 0.5f;
			float outerRadius = half - 1.5f;
			float innerRadius = outerRadius - Mathf.Max(5f, size * 0.075f);
			for (int y = 0; y < size; y++)
			{
				for (int x = 0; x < size; x++)
				{
					float dx = x + 0.5f - half;
					float dy = y + 0.5f - half;
					float dist = Mathf.Sqrt(dx * dx + dy * dy);
					float alpha;
					if (filled)
					{
						alpha = Mathf.Clamp01(outerRadius - dist + 0.5f);
					}
					else
					{
						float outerAlpha = Mathf.Clamp01(outerRadius - dist + 0.5f);
						float innerAlpha = Mathf.Clamp01(innerRadius - dist + 0.5f);
						alpha = Mathf.Clamp01(outerAlpha - innerAlpha);
					}
					byte a = (byte)Mathf.RoundToInt(alpha * 255f);
					pixels[y * size + x] = new Color32(255, 255, 255, a);
				}
			}
			texture.SetPixels32(pixels);
			texture.Apply(false, true);
			return texture;
		}

		private static Texture2D BuildRoundedPillTexture()
		{
			Texture2D texture = new Texture2D(PillSize, PillSize, TextureFormat.RGBA32, false);
			texture.name = "BRC_TouchRoundedPillTex";
			texture.wrapMode = TextureWrapMode.Clamp;
			texture.filterMode = FilterMode.Bilinear;
			texture.hideFlags = HideFlags.HideAndDontSave;

			Color32[] pixels = new Color32[PillSize * PillSize];
			float half = PillSize * 0.5f;
			float rectHalf = half - 1f;
			float radius = PillCornerRadius;
			float innerHalf = rectHalf - radius;
			for (int y = 0; y < PillSize; y++)
			{
				for (int x = 0; x < PillSize; x++)
				{
					float px = x + 0.5f - half;
					float py = y + 0.5f - half;
					float qx = Mathf.Max(Mathf.Abs(px) - innerHalf, 0f);
					float qy = Mathf.Max(Mathf.Abs(py) - innerHalf, 0f);
					float dist = Mathf.Sqrt(qx * qx + qy * qy) - radius;
					float alpha = Mathf.Clamp01(0.5f - dist);
					byte a = (byte)Mathf.RoundToInt(alpha * 255f);
					pixels[y * PillSize + x] = new Color32(255, 255, 255, a);
				}
			}
			texture.SetPixels32(pixels);
			texture.Apply(false, true);
			return texture;
		}
	}
}
