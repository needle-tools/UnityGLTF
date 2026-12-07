using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using UnityGLTF;
using UnityGLTF.Plugins;
using Object = UnityEngine.Object;

/// <summary>
/// Material colors animated with KHR_animation_pointer (KhronosGroup/UnityGLTF#921).
///
/// What the specs define:
/// - All color factors are linear: baseColorFactor and emissiveFactor (core schema: "linear factors", alpha is linear too),
///   specularColorFactor (KHR_materials_specular: "The value is linear", range [0, +inf)), sheenColorFactor
///   (KHR_materials_sheen: "in linear space"), attenuationColor (KHR_materials_volume: used as a physical quantity,
///   sigma = -log(c) / d).
/// - KHR_animation_pointer resolves pointers with the glTF Asset Object Model, where all of them are plain float3 / float4.
///   So keyframes are interpolated per component on these linear values (core spec, "Computing Interpolated Values"):
///   LINEAR v = (1 - t) * v_k + t * v_k+1, CUBICSPLINE Hermite with the tangents multiplied by the segment duration.
/// - emissiveStrength (KHR_materials_emissive_strength) multiplies the emissive value.
///
/// How the tests measure: they sample the imported clip and read the renderer's MaterialPropertyBlock, which holds the
/// values Unity uploads to the shader (for Color properties after the sRGB → linear conversion of linear color space
/// projects). They don't depend on how the importer represents the curves (Color or Vector properties, number of keys).
/// The animation tests compare with a static import of the same glTF value, so they only test the animation import;
/// the static tests check that static factors reach the shader as the glTF value.
///
/// Values are compared in display encoding (sRGB in linear color space projects): a tolerance of 1/255 there means
/// "no visible difference on an 8-bit display", independent of the brightness.
/// </summary>
public class AnimationPointerColorTests
{
	// in display encoding, see AssertShaderColor
	private const float KeyTolerance = 0.5f / 255f;
	private const float InterpolationTolerance = 1f / 255f;
	private const float AlphaTolerance = 0.5f / 255f;
	private const int RenderLayer = 31;

	public class ColorProperty
	{
		public string Name;
		/// <summary>Path of the factor in the glTF material, e.g. "extensions/KHR_materials_sheen/sheenColorFactor"</summary>
		public string GltfPath;
		public string Extension;
		public int Components;
		public bool Unlit;
		public override string ToString() => Unlit ? Name + " (unlit)" : Name;
	}

	private static readonly ColorProperty BaseColor = new ColorProperty { Name = "baseColorFactor", GltfPath = "pbrMetallicRoughness/baseColorFactor", Components = 4 };
	private static readonly ColorProperty UnlitBaseColor = new ColorProperty { Name = "baseColorFactor", GltfPath = "pbrMetallicRoughness/baseColorFactor", Components = 4, Unlit = true, Extension = "KHR_materials_unlit" };
	private static readonly ColorProperty Emissive = new ColorProperty { Name = "emissiveFactor", GltfPath = "emissiveFactor", Components = 3 };
	private static readonly ColorProperty SpecularColor = new ColorProperty { Name = "specularColorFactor", GltfPath = "extensions/KHR_materials_specular/specularColorFactor", Extension = "KHR_materials_specular", Components = 3 };
	private static readonly ColorProperty SheenColor = new ColorProperty { Name = "sheenColorFactor", GltfPath = "extensions/KHR_materials_sheen/sheenColorFactor", Extension = "KHR_materials_sheen", Components = 3 };
	private static readonly ColorProperty AttenuationColor = new ColorProperty { Name = "attenuationColor", GltfPath = "extensions/KHR_materials_volume/attenuationColor", Extension = "KHR_materials_volume", Components = 3 };

	private static readonly ColorProperty[] Properties = { BaseColor, UnlitBaseColor, Emissive, SpecularColor, SheenColor, AttenuationColor };

	public class RampCase
	{
		public ColorProperty Property;
		public string Name;
		public Color Start, End;
		public override string ToString() => $"{Property}, {Name}";
	}

	/// <summary>Key pairs where interpolating gamma-encoded values differs clearly from interpolating linear values</summary>
	private static readonly (string name, Color start, Color end)[] Ramps =
	{
		("black to white", new Color(0, 0, 0, 1), new Color(1, 1, 1, 1)),
		("red to green", new Color(1, 0, 0, 1), new Color(0, 1, 0, 1)),
		("dark blue to orange", new Color(0.02f, 0.05f, 0.4f, 1), new Color(0.9f, 0.35f, 0.02f, 1)),
	};

	private static readonly RampCase[] PropertyRamps =
		(from p in Properties
		 from r in Ramps
		 select new RampCase { Property = p, Name = r.name, Start = r.start, End = r.end })
		// specularColorFactor has no upper limit (KHR_materials_specular converts reflectance with a factor of 2)
		.Append(new RampCase { Property = SpecularColor, Name = "above one", Start = new Color(0, 0, 0, 1), End = new Color(2, 1.5f, 1, 1) })
		.ToArray();

	private List<Object> objects;

	[SetUp]
	public void SetUp() => objects = new List<Object>();

	[TearDown]
	public void TearDown()
	{
		foreach (var o in objects)
			if (o) Object.DestroyImmediate(o);
	}

	#region Static factors (reference)

	private static readonly ColorProperty[] StaticProperties = Properties.Where(p => p != AttenuationColor).ToArray();

	// A static factor reaches the shader as the glTF value
	[UnityTest]
	public IEnumerator Import_StaticColor_ReachesShader([ValueSource(nameof(StaticProperties))] ColorProperty property)
	{
		var color = new Color(0.5f, 0.25f, 0.1f, 1f);
		var actual = Vector4.zero;
		yield return ImportStatic(property, color, null, v => actual = v);

		AssertShaderColor(ExpectedShaderValue(color), actual, 3, KeyTolerance, "static factor");
	}

	// Not part of the animation issue: the importer sets the linear value on a non-HDR Color property, which Unity linearizes again
	[UnityTest]
	[Category("AttenuationColorSpace")]
	public IEnumerator Import_StaticAttenuationColor_ReachesShader()
	{
		var color = new Color(0.5f, 0.25f, 0.1f, 1f);
		var actual = Vector4.zero;
		yield return ImportStatic(AttenuationColor, color, null, v => actual = v);

		AssertShaderColor(ExpectedShaderValue(color), actual, 3, KeyTolerance, "static factor");
	}

	#endregion

	#region Animated factors

	// At the keys, the animated factor reaches the shader like a static factor with the key's value
	[UnityTest]
	public IEnumerator Import_AnimatedColor_AtKeys_MatchesStaticFactor([ValueSource(nameof(Properties))] ColorProperty property)
	{
		var start = new Color(0.1f, 0.3f, 0.6f, 1f);
		var end = new Color(0.8f, 0.5f, 0.2f, 1f);
		Imported imported = null;
		yield return Import(CreateGlb(property, start, null, Linear(start, end, property.Components)), i => imported = i);

		foreach (var (t, value) in new[] { (0f, start), (1f, end) })
		{
			var expected = Vector4.zero;
			yield return ImportStatic(property, value, null, v => expected = v);
			AssertShaderColor(expected, imported.SampleShaderValue(property.Name, t), 3, KeyTolerance, $"at the key t={t}");
		}
	}

	// Between two keys, LINEAR interpolation happens on the linear values
	[UnityTest]
	public IEnumerator Import_AnimatedColor_InterpolatesInLinearSpace([ValueSource(nameof(PropertyRamps))] RampCase ramp)
	{
		Imported imported = null;
		yield return Import(CreateGlb(ramp.Property, ramp.Start, null, Linear(ramp.Start, ramp.End, ramp.Property.Components)), i => imported = i);

		foreach (var t in new[] { 0.25f, 0.5f, 0.75f })
		{
			var expected = Vector4.zero;
			yield return ImportStatic(ramp.Property, Color.LerpUnclamped(ramp.Start, ramp.End, t), null, v => expected = v);
			AssertShaderColor(expected, imported.SampleShaderValue(ramp.Property.Name, t), 3, InterpolationTolerance, $"at t={t}");
		}
	}

	// Alpha is linear, not color converted, and comes from the 4th component (it used the blue channel before)
	[UnityTest]
	public IEnumerator Import_AnimatedBaseColorAlpha_UsesAlphaChannel()
	{
		var start = new Color(0.2f, 0.4f, 0.9f, 1f);
		var end = new Color(0.8f, 0.6f, 0.1f, 0.25f);
		Imported imported = null;
		yield return Import(CreateGlb(BaseColor, start, null, Linear(start, end, 4)), i => imported = i);

		foreach (var t in new[] { 0f, 0.5f, 1f })
			Assert.AreEqual(Mathf.Lerp(start.a, end.a, t), imported.SampleShaderValue(BaseColor.Name, t).w, AlphaTolerance, $"alpha at t={t}");
	}

	// An animated emissiveFactor is multiplied by the static emissiveStrength, also between the keys (HDR values)
	[UnityTest]
	public IEnumerator Import_AnimatedEmissiveFactor_WithEmissiveStrength_MatchesStatic()
	{
		const float strength = 4f;
		var start = new Color(0.05f, 0.2f, 0.6f, 1f);
		var end = new Color(0.8f, 0.4f, 0.1f, 1f);
		var extensions = EmissiveStrength(strength);
		Imported imported = null;
		yield return Import(CreateGlb(Emissive, start, extensions, Linear(start, end, 3)), i => imported = i);

		foreach (var t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
		{
			var expected = Vector4.zero;
			yield return ImportStatic(Emissive, Color.Lerp(start, end, t), extensions, v => expected = v);
			AssertShaderColor(expected, imported.SampleShaderValue(Emissive.Name, t), 3, t == 0 || t == 1 ? KeyTolerance : InterpolationTolerance, $"at t={t}");
		}
	}

	// An animated emissiveStrength multiplies the static emissiveFactor
	[UnityTest]
	public IEnumerator Import_AnimatedEmissiveStrength_MatchesStatic()
	{
		var factor = new Color(0.5f, 0.25f, 0.1f, 1f);
		const float start = 1f, end = 5f;
		var animation = new AnimationData
		{
			Path = EmissiveStrengthPath,
			Times = new[] { 0f, 1f },
			Values = new[] { new[] { start }, new[] { end } },
		};
		Imported imported = null;
		yield return Import(CreateGlb(Emissive, factor, EmissiveStrength(start), animation), i => imported = i);

		foreach (var t in new[] { 0f, 0.5f, 1f })
		{
			var expected = Vector4.zero;
			yield return ImportStatic(Emissive, factor, EmissiveStrength(Mathf.Lerp(start, end, t)), v => expected = v);
			AssertShaderColor(expected, imported.SampleShaderValue(Emissive.Name, t), 3, KeyTolerance, $"at t={t}");
		}
	}

	// CUBICSPLINE: tangents are derivatives of the linear values (not colors), multiplied by the segment duration
	[UnityTest]
	public IEnumerator Import_CubicSplineColor_InterpolatesInLinearSpace()
	{
		// a 2 s segment, so a missing multiplication with the duration changes the curve
		const float duration = 2f;
		var v0 = new Color(0.1f, 0.2f, 0.3f, 1f);
		var v1 = new Color(0.8f, 0.6f, 0.4f, 1f);
		var out0 = new Color(0.75f, 0.25f, -0.25f, 0f);
		var in1 = new Color(-0.25f, 0.25f, 0.75f, 0f);
		var animation = new AnimationData
		{
			Interpolation = "CUBICSPLINE",
			Times = new[] { 0f, duration },
			// in-tangent, value, out-tangent per key
			Values = new[] { Color.clear, v0, out0, in1, v1, Color.clear }.Select(c => ToFloats(c, 4)).ToArray(),
		};
		Imported imported = null;
		yield return Import(CreateGlb(BaseColor, v0, null, animation), i => imported = i);

		foreach (var time in new[] { 0f, 0.5f, 1f, 1.5f, duration })
		{
			var actual = imported.SampleShaderValue(BaseColor.Name, time);
			Assert.IsFalse(float.IsNaN(actual.x) || float.IsNaN(actual.y) || float.IsNaN(actual.z), $"NaN at {time}s: {actual}");
			var expected = Vector4.zero;
			yield return ImportStatic(BaseColor, Hermite(v0, out0, v1, in1, duration, time / duration), null, v => expected = v);
			AssertShaderColor(expected, actual, 3, InterpolationTolerance, $"at {time}s");
		}
	}

	// End to end: the rendered color of an unlit material (KHR_materials_unlit: the output is the base color)
	[UnityTest]
	public IEnumerator Render_AnimatedUnlitBaseColor_InterpolatesInLinearSpace()
	{
		Assume.That(SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null, "needs a graphics device");
		var start = new Color(0, 0, 0, 1);
		var end = new Color(1, 1, 1, 1);
		Imported imported = null;
		yield return Import(CreateGlb(UnlitBaseColor, start, null, Linear(start, end, 4)), i => imported = i);

		foreach (var t in new[] { 0f, 0.5f, 1f })
		{
			imported.Sample(t);
			var pixel = Render(imported.Renderer);
			AssertShaderColor(ExpectedShaderValue(Color.Lerp(start, end, t)), pixel, 3, InterpolationTolerance, $"rendered pixel at t={t}");
		}
	}

	#endregion

	#region Export

	// glTF → Unity → glTF: the exported animation has the original values at the keys.
	// The colors are no fixed points of the sRGB encoding (unlike 0 and 1), so a wrong color conversion changes them.
	[UnityTest]
	public IEnumerator Roundtrip_GltfToUnityToGltf_KeepsKeyValues([ValueSource(nameof(Properties))] ColorProperty property)
	{
		var start = new Color(0.1f, 0.3f, 0.6f, 1f);
		var end = new Color(0.8f, 0.5f, 0.2f, 1f);
		JObject json = null;
		byte[] bytes = null;
		yield return Import(CreateGlb(property, start, null, Linear(start, end, property.Components)), i => (json, bytes) = Export(i.Root));

		foreach (var (t, value) in new[] { (0f, start), (1f, end) })
			AssertGltfColor(value, ExportedValue(json, bytes, property, t), 3, KeyTolerance, $"exported value at the key t={t}");
	}

	// glTF → Unity → glTF: the exported animation has the original values between the keys
	[UnityTest]
	public IEnumerator Roundtrip_GltfToUnityToGltf_KeepsInterpolatedColor([ValueSource(nameof(PropertyRamps))] RampCase ramp)
	{
		JObject json = null;
		byte[] bytes = null;
		yield return Import(CreateGlb(ramp.Property, ramp.Start, null, Linear(ramp.Start, ramp.End, ramp.Property.Components)), i => (json, bytes) = Export(i.Root));

		foreach (var t in new[] { 0.25f, 0.5f, 0.75f })
			AssertGltfColor(Color.LerpUnclamped(ramp.Start, ramp.End, t), ExportedValue(json, bytes, ramp.Property, t), 3, InterpolationTolerance, $"exported value at t={t}");
	}

	// glTF → Unity → glTF: alpha is exported from the alpha channel, unconverted
	[UnityTest]
	public IEnumerator Roundtrip_GltfToUnityToGltf_KeepsBaseColorAlpha()
	{
		var start = new Color(0.2f, 0.4f, 0.9f, 1f);
		var end = new Color(0.8f, 0.6f, 0.1f, 0.25f);
		JObject json = null;
		byte[] bytes = null;
		yield return Import(CreateGlb(BaseColor, start, null, Linear(start, end, 4)), i => (json, bytes) = Export(i.Root));

		foreach (var t in new[] { 0f, 0.5f, 1f })
		{
			var exported = ExportedValue(json, bytes, BaseColor, t);
			Assert.AreEqual(4, exported.Length, "exported baseColorFactor component count");
			Assert.AreEqual(Mathf.Lerp(start.a, end.a, t), exported[3], AlphaTolerance, $"exported alpha at t={t}");
		}
	}

	// glTF → Unity → glTF: emissiveFactor × emissiveStrength of the export (however it is split) is the original value.
	// A viewer multiplies the interpolated factor with the interpolated strength.
	[UnityTest]
	public IEnumerator Roundtrip_AnimatedEmissiveFactor_WithEmissiveStrength_KeepsValue()
	{
		const float strength = 4f;
		var start = new Color(0.05f, 0.2f, 0.6f, 1f);
		var end = new Color(0.8f, 0.4f, 0.1f, 1f);
		JObject json = null;
		byte[] bytes = null;
		yield return Import(CreateGlb(Emissive, start, EmissiveStrength(strength), Linear(start, end, 3)), i => (json, bytes) = Export(i.Root));

		foreach (var t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
			AssertGltfColor(Color.Lerp(start, end, t) * strength, ExportedValue(json, bytes, Emissive, t), 3,
				t == 0 || t == 1 ? KeyTolerance : InterpolationTolerance, $"exported emissiveFactor × emissiveStrength at t={t}");
	}

	// glTF → Unity → glTF: an animated emissiveStrength with a static emissiveFactor
	[UnityTest]
	public IEnumerator Roundtrip_AnimatedEmissiveStrength_KeepsValue()
	{
		var factor = new Color(0.5f, 0.25f, 0.1f, 1f);
		const float start = 1f, end = 5f;
		var animation = new AnimationData
		{
			Path = EmissiveStrengthPath,
			Times = new[] { 0f, 1f },
			Values = new[] { new[] { start }, new[] { end } },
		};
		JObject json = null;
		byte[] bytes = null;
		yield return Import(CreateGlb(Emissive, factor, EmissiveStrength(start), animation), i => (json, bytes) = Export(i.Root));

		foreach (var t in new[] { 0f, 0.5f, 1f })
			AssertGltfColor(factor * Mathf.Lerp(start, end, t), ExportedValue(json, bytes, Emissive, t), 3,
				t == 0 || t == 1 ? KeyTolerance : InterpolationTolerance, $"exported emissiveFactor × emissiveStrength at t={t}");
	}

	// Unity → glTF: a glTF viewer interpolating the exported animation shows what Unity plays back
	[Test]
	public void Export_AnimatedColor_MatchesUnityPlayback()
	{
		var start = new Color(0, 0, 0, 1);
		var end = new Color(1, 1, 1, 1);
		var root = CreateAnimatedQuad(start, end, out var renderer, out var clip);
		var (json, bytes) = Export(root);

		var sampler = PointerSampler(json, BaseColor);
		foreach (var t in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
		{
			clip.SampleAnimation(root, t);
			var unity = ReadPropertyBlock(renderer, BaseColor.Name);
			var exported = EvaluateSampler(json, bytes, sampler, t);
			AssertShaderColor(unity, ExpectedShaderValue(new Color(exported[0], exported[1], exported[2], 1)), 3, InterpolationTolerance, $"at t={t}: Unity playback vs. exported");
		}
	}

	#endregion

	#region Expected values

	/// <summary>The value the shader gets for a linear glTF color: gamma-encoded in gamma color space projects</summary>
	private static Vector4 ExpectedShaderValue(Color linear)
	{
		if (QualitySettings.activeColorSpace == ColorSpace.Linear) return linear;
		var gamma = linear.gamma;
		return new Vector4(gamma.r, gamma.g, gamma.b, linear.a);
	}

	/// <summary>
	/// The value the shader gets for a static material property. In linear color space projects Unity converts non-HDR
	/// Color properties from sRGB to linear, HDR Color and Vector properties are used as they are (Material.SetColor).
	/// </summary>
	private static Vector4 StaticShaderValue(Material material, string name)
	{
		Assert.IsTrue(material.HasProperty(name), $"{material.shader.name} has no {name}");
		var shader = material.shader;
		var index = shader.FindPropertyIndex(name);
		var color = material.GetColor(name);
		if (QualitySettings.activeColorSpace == ColorSpace.Linear && shader.GetPropertyType(index) == ShaderPropertyType.Color &&
		    (shader.GetPropertyFlags(index) & ShaderPropertyFlags.HDR) == 0)
			color = color.linear;
		return color;
	}

	/// <summary>Imports a file with a static factor and returns the value the shader gets for it</summary>
	private IEnumerator ImportStatic(ColorProperty property, Color factor, JObject materialExtensions, Action<Vector4> onValue)
	{
		Imported imported = null;
		yield return Import(CreateGlb(property, factor, materialExtensions), i => imported = i);
		onValue(StaticShaderValue(imported.Material, property.Name));
	}

	/// <summary>Cubic Hermite spline as in the glTF specification, s is the segment-normalized time</summary>
	private static Color Hermite(Color v0, Color b0, Color v1, Color a1, float duration, float s)
	{
		var s2 = s * s;
		var s3 = s2 * s;
		return (2 * s3 - 3 * s2 + 1) * v0 + (s3 - 2 * s2 + s) * duration * b0 + (-2 * s3 + 3 * s2) * v1 + (s3 - s2) * duration * a1;
	}

	/// <summary>sRGB encoding for shader values of linear color space projects, gamma projects already use encoded values</summary>
	private static float EncodeShaderValue(float value) =>
		QualitySettings.activeColorSpace == ColorSpace.Linear ? EncodeSRGB(value) : value;

	private static float EncodeSRGB(float value) => Mathf.Sign(value) * Mathf.LinearToGammaSpace(Mathf.Abs(value));

	/// <summary>Compares values the shader gets, in display encoding</summary>
	private static void AssertShaderColor(Vector4 expected, Vector4 actual, int components, float tolerance, string message) =>
		AssertEncoded(expected, actual, components, tolerance, message, EncodeShaderValue);

	/// <summary>Compares linear glTF values, in sRGB encoding</summary>
	private static void AssertGltfColor(Color expected, float[] actual, int components, float tolerance, string message)
	{
		Assert.GreaterOrEqual(actual.Length, components, $"{message}: component count");
		AssertEncoded(expected, new Vector4(actual[0], actual[1], actual[2], actual.Length > 3 ? actual[3] : 1), components, tolerance, message, EncodeSRGB);
	}

	private static void AssertEncoded(Vector4 expected, Vector4 actual, int components, float tolerance, string message, Func<float, float> encode)
	{
		var actualText = string.Join(", ", Enumerable.Range(0, components).Select(i => actual[i].ToString("F4")));
		var expectedText = string.Join(", ", Enumerable.Range(0, components).Select(i => expected[i].ToString("F4")));
		for (var i = 0; i < components; i++)
		{
			Assert.IsFalse(float.IsNaN(actual[i]), $"{message}: got NaN ({actualText})");
			Assert.AreEqual(encode(expected[i]), encode(actual[i]), tolerance,
				$"{message}: expected ({expectedText}), got ({actualText}), component {"rgba"[i]} (compared in display encoding, tolerance {tolerance * 255:0.#}/255)");
		}
	}

	#endregion

	#region glTF files

	private class AnimationData
	{
		/// <summary>Path of the animated property in the material, null for the tested color property</summary>
		public string Path;
		public string Interpolation = "LINEAR";
		public float[] Times;
		/// <summary>One array of components per output element (for CUBICSPLINE: in-tangent, value, out-tangent per key)</summary>
		public float[][] Values;
	}

	private static AnimationData Linear(Color start, Color end, int components) =>
		new AnimationData { Times = new[] { 0f, 1f }, Values = new[] { ToFloats(start, components), ToFloats(end, components) } };

	private static float[] ToFloats(Color color, int components) =>
		components == 4 ? new[] { color.r, color.g, color.b, color.a } : new[] { color.r, color.g, color.b };

	private const string EmissiveStrengthPath = "extensions/KHR_materials_emissive_strength/emissiveStrength";

	private static JObject EmissiveStrength(float strength) =>
		new JObject { ["KHR_materials_emissive_strength"] = new JObject { ["emissiveStrength"] = strength } };

	/// <summary>A triangle with one material that sets the factor, optionally with an animation using KHR_animation_pointer</summary>
	private static byte[] CreateGlb(ColorProperty property, Color factor, JObject materialExtensions, AnimationData animation = null)
	{
		var bin = new List<byte>();
		var bufferViews = new JArray();
		var accessors = new JArray();
		int AddAccessor(float[] data, string type, JObject extra = null)
		{
			var bytes = new byte[data.Length * 4];
			Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
			bufferViews.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = bin.Count, ["byteLength"] = bytes.Length });
			bin.AddRange(bytes);
			var componentCount = type == "SCALAR" ? 1 : type[3] - '0';
			var accessor = new JObject { ["bufferView"] = bufferViews.Count - 1, ["componentType"] = 5126, ["count"] = data.Length / componentCount, ["type"] = type };
			if (extra != null) accessor.Merge(extra);
			accessors.Add(accessor);
			return accessors.Count - 1;
		}

		var position = AddAccessor(new float[] { 0, 0, 0, 1, 0, 0, 0, 2, 0 }, "VEC3", JObject.Parse("{\"min\":[0,0,0],\"max\":[1,2,0]}"));

		var material = new JObject { ["name"] = "Color", ["doubleSided"] = true };
		SetPath(material, property.GltfPath, new JArray(ToFloats(factor, property.Components)));
		if (property.Unlit) SetPath(material, "extensions/KHR_materials_unlit", new JObject());
		if (property.Extension == "KHR_materials_volume")
		{
			// a volume needs a non-zero thickness and an extension that lets light into the volume (KHR_materials_volume)
			SetPath(material, "extensions/KHR_materials_volume/thicknessFactor", 1f);
			SetPath(material, "extensions/KHR_materials_transmission/transmissionFactor", 1f);
		}
		if (materialExtensions != null) SetPath(material, "extensions", materialExtensions);

		var extensionsUsed = new HashSet<string>();
		if (material["extensions"] is JObject used)
			foreach (var p in used.Properties()) extensionsUsed.Add(p.Name);

		var json = new JObject
		{
			["asset"] = new JObject { ["version"] = "2.0" },
			["scene"] = 0,
			["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(0) }),
			["nodes"] = new JArray(new JObject { ["name"] = "Triangle", ["mesh"] = 0 }),
			["meshes"] = new JArray(new JObject { ["primitives"] = new JArray(new JObject { ["attributes"] = new JObject { ["POSITION"] = position }, ["material"] = 0 }) }),
			["materials"] = new JArray(material),
		};

		if (animation != null)
		{
			extensionsUsed.Add("KHR_animation_pointer");
			var components = animation.Values[0].Length;
			var input = AddAccessor(animation.Times, "SCALAR", new JObject { ["min"] = new JArray(animation.Times.Min()), ["max"] = new JArray(animation.Times.Max()) });
			var output = AddAccessor(animation.Values.SelectMany(v => v).ToArray(), components == 1 ? "SCALAR" : "VEC" + components);
			json["animations"] = new JArray(new JObject
			{
				["name"] = "Color",
				["samplers"] = new JArray(new JObject { ["input"] = input, ["output"] = output, ["interpolation"] = animation.Interpolation }),
				["channels"] = new JArray(new JObject
				{
					["sampler"] = 0,
					["target"] = new JObject
					{
						["path"] = "pointer",
						["extensions"] = new JObject { ["KHR_animation_pointer"] = new JObject { ["pointer"] = "/materials/0/" + (animation.Path ?? property.GltfPath) } },
					},
				}),
			});
		}

		json["accessors"] = accessors;
		json["bufferViews"] = bufferViews;
		json["buffers"] = new JArray(new JObject { ["byteLength"] = bin.Count });
		if (extensionsUsed.Count > 0) json["extensionsUsed"] = new JArray(extensionsUsed.OrderBy(x => x));

		return GlbTestFile.Write(2, GlbTestFile.Json(json.ToString(Newtonsoft.Json.Formatting.None)), GlbTestFile.Bin(bin.ToArray()));
	}

	private static void SetPath(JObject root, string path, JToken value)
	{
		var parts = path.Split('/');
		var parent = root;
		foreach (var part in parts.Take(parts.Length - 1))
		{
			if (!(parent[part] is JObject child)) parent[part] = child = new JObject();
			parent = child;
		}
		if (parent[parts.Last()] is JObject existing && value is JObject merge) existing.Merge(merge);
		else parent[parts.Last()] = value;
	}

	private static JToken PointerSampler(JObject json, ColorProperty property)
	{
		var sampler = FindPointerSampler(json, property.GltfPath, out _);
		Assert.IsNotNull(sampler, $"No animation pointer ending in /{property.GltfPath}, found: " + string.Join(", ", ExportedPointers(json)));
		return sampler;
	}

	/// <summary>The sampler of the exported animation pointer to the material property, null if it isn't animated</summary>
	private static JToken FindPointerSampler(JObject json, string gltfPath, out int materialIndex)
	{
		materialIndex = -1;
		var animation = json["animations"]?.Single();
		Assert.IsNotNull(animation, "no animation exported");
		var pointerEnd = "/" + gltfPath;
		var channel = animation["channels"].SingleOrDefault(c => Pointer(c)?.EndsWith(pointerEnd) == true);
		if (channel == null) return null;
		// "/materials/<index>/..."
		materialIndex = int.Parse(Pointer(channel).Split('/')[2]);
		return animation["samplers"][(int)channel["sampler"]];
	}

	private static string Pointer(JToken channel) => (string)channel["target"]?["extensions"]?["KHR_animation_pointer"]?["pointer"];

	private static IEnumerable<string> ExportedPointers(JObject json) =>
		json["animations"]?.SelectMany(a => a["channels"]).Select(c => Pointer(c) ?? (string)c["target"]?["path"]) ?? Enumerable.Empty<string>();

	/// <summary>
	/// The value of the exported property at time t, as a glTF viewer computes it. For emissiveFactor this is
	/// emissiveFactor × emissiveStrength (KHR_materials_emissive_strength), each animated or static.
	/// </summary>
	private static float[] ExportedValue(JObject json, byte[] bytes, ColorProperty property, float t)
	{
		if (property != Emissive)
			return EvaluateSampler(json, bytes, PointerSampler(json, property), t);

		var factorSampler = FindPointerSampler(json, Emissive.GltfPath, out var factorMaterial);
		var strengthSampler = FindPointerSampler(json, EmissiveStrengthPath, out var strengthMaterial);
		Assert.IsTrue(factorSampler != null || strengthSampler != null, "No emissive animation exported, found: " + string.Join(", ", ExportedPointers(json)));
		var material = json["materials"][factorSampler != null ? factorMaterial : strengthMaterial];

		var factor = factorSampler != null
			? EvaluateSampler(json, bytes, factorSampler, t)
			: material["emissiveFactor"]?.Select(x => (float)x).ToArray() ?? new float[3];
		var strength = strengthSampler != null
			? EvaluateSampler(json, bytes, strengthSampler, t)[0]
			: (float?)material["extensions"]?["KHR_materials_emissive_strength"]?["emissiveStrength"] ?? 1f;
		return factor.Take(3).Select(v => v * strength).ToArray();
	}

	/// <summary>Evaluates an exported STEP or LINEAR sampler like a glTF viewer: componentwise on the stored (linear) values</summary>
	private static float[] EvaluateSampler(JObject json, byte[] bytes, JToken sampler, float t)
	{
		var interpolation = (string)sampler["interpolation"] ?? "LINEAR";
		Assert.That(interpolation, Is.EqualTo("LINEAR").Or.EqualTo("STEP"), "exported interpolation");
		var times = GltfFile.ReadAccessor(bytes, json, (int)sampler["input"]).Select(x => x[0]).ToArray();
		var values = GltfFile.ReadAccessor(bytes, json, (int)sampler["output"]);
		if (t <= times[0]) return values[0];
		if (t >= times[times.Length - 1]) return values[values.Length - 1];
		var i = Array.FindLastIndex(times, x => x <= t);
		if (interpolation == "STEP") return values[i];
		var f = (t - times[i]) / (times[i + 1] - times[i]);
		return values[i].Select((v, c) => Mathf.Lerp(v, values[i + 1][c], f)).ToArray();
	}

	#endregion

	#region Import, export, rendering

	private class Imported
	{
		public GameObject Root;
		public GameObject AnimationRoot;
		public Renderer Renderer;
		public Material Material;
		public AnimationClip[] Clips;

		public void Sample(float time)
		{
			Assert.IsNotNull(Clips, "no animation imported");
			Assert.IsNotEmpty(Clips, "no animation imported");
			foreach (var clip in Clips)
			{
				// glTF clamps to the first / last key outside the keys, imported clips loop instead
				clip.wrapMode = WrapMode.ClampForever;
				clip.SampleAnimation(AnimationRoot, time);
			}
		}

		/// <summary>The value the shader gets for the animated property at the given time</summary>
		public Vector4 SampleShaderValue(string property, float time)
		{
			Sample(time);
			return ReadPropertyBlock(Renderer, property);
		}
	}

	private static Vector4 ReadPropertyBlock(Renderer renderer, string property)
	{
		var block = new MaterialPropertyBlock();
		renderer.GetPropertyBlock(block);
		Assert.IsTrue(block.HasProperty(property), $"The animation doesn't set {property} on {renderer.name} ({renderer.sharedMaterial.shader.name})");
		return block.GetVector(property);
	}

	private GLTFSettings CreateSettings()
	{
		var settings = ScriptableObject.CreateInstance<GLTFSettings>();
		objects.Add(settings);
		objects.AddRange(settings.ImportPlugins);
		objects.AddRange(settings.ExportPlugins);
		settings.UseMainCameraVisibility = false;
		settings.ExportAnimations = true;

		var materialExport = settings.ExportPlugins.OfType<MaterialExtensionsExport>().Single();
		materialExport.Enabled = true;
		materialExport.KHR_materials_sheen = materialExport.KHR_materials_specular = materialExport.KHR_materials_volume =
			materialExport.KHR_materials_transmission = materialExport.KHR_materials_emissive_strength = true;
		var materialImport = settings.ImportPlugins.OfType<MaterialExtensionsImport>().Single();
		materialImport.Enabled = true;
		materialImport.KHR_materials_sheen = materialImport.KHR_materials_specular = materialImport.KHR_materials_volume =
			materialImport.KHR_materials_transmission = materialImport.KHR_materials_emissive_strength = true;
		settings.ExportPlugins.OfType<AnimationPointerExport>().Single().Enabled = true;
		settings.ImportPlugins.OfType<AnimationPointerImport>().Single().Enabled = true;
		return settings;
	}

	private IEnumerator Import(byte[] glb, Action<Imported> onLoaded)
	{
		var options = new ImportOptions
		{
			ImportContext = new GLTFImportContext(null, CreateSettings()),
			AnimationMethod = AnimationMethod.Legacy,
		};
		var importer = new GLTFSceneImporter(new MemoryStream(glb), options);
		try
		{
			var task = importer.LoadSceneAsync();
			while (!task.IsCompleted) yield return null;
			Assert.IsNull(task.Exception, task.Exception?.ToString());

			var created = importer.CreatedObject;
			Assert.IsTrue(created, "no object created");
			objects.Add(created);
			var renderer = created.GetComponentInChildren<Renderer>();
			objects.AddRange(renderer.sharedMaterials);
			if (importer.CreatedAnimationClips != null) objects.AddRange(importer.CreatedAnimationClips);
			var animation = created.GetComponentInChildren<Animation>();
			onLoaded(new Imported
			{
				Root = created,
				AnimationRoot = animation ? animation.gameObject : created,
				Renderer = renderer,
				Material = renderer.sharedMaterial,
				Clips = importer.CreatedAnimationClips,
			});
		}
		finally
		{
			importer.Dispose();
		}
	}

	private (JObject json, byte[] bytes) Export(GameObject root)
	{
		var exporter = new GLTFSceneExporter(root.transform, new ExportContext(CreateSettings()));
		var bytes = exporter.SaveGLBToByteArray("Color");
		return (GltfFile.Parse(bytes), bytes);
	}

	/// <summary>A quad with a PBRGraph material whose baseColorFactor is animated with two linear keys, like an animation authored in Unity</summary>
	private GameObject CreateAnimatedQuad(Color start, Color end, out Renderer renderer, out AnimationClip clip)
	{
		var root = new GameObject("Root");
		objects.Add(root);
		var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
		quad.name = "Quad";
		quad.transform.SetParent(root.transform, false);

		var shader = Shader.Find("UnityGLTF/PBRGraph");
		Assert.IsNotNull(shader, "Shader UnityGLTF/PBRGraph not found");
		var material = new Material(shader) { name = "Color" };
		objects.Add(material);
		material.SetColor(BaseColor.Name, start);
		renderer = quad.GetComponent<Renderer>();
		renderer.sharedMaterial = material;

		clip = new AnimationClip { name = "Color" };
		objects.Add(clip);
		foreach (var (channel, a, b) in new[] { ("r", start.r, end.r), ("g", start.g, end.g), ("b", start.b, end.b), ("a", start.a, end.a) })
			clip.SetCurve(quad.name, typeof(MeshRenderer), $"material.{BaseColor.Name}.{channel}", AnimationCurve.Linear(0, a, 1, b));
		var controller = new AnimatorController { name = "Color" };
		objects.Add(controller);
		controller.AddLayer("Base Layer");
		controller.layers[0].stateMachine.AddState(clip.name).motion = clip;
		root.AddComponent<Animator>().runtimeAnimatorController = controller;
		return root;
	}

	/// <summary>Renders the renderer alone into a linear float texture and returns the color in the center</summary>
	private Vector4 Render(Renderer renderer)
	{
		var previousLayer = renderer.gameObject.layer;
		renderer.gameObject.layer = RenderLayer;
		var cameraObject = new GameObject("Camera");
		objects.Add(cameraObject);
		var target = new RenderTexture(4, 4, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
		var readback = new Texture2D(4, 4, TextureFormat.RGBAFloat, false, true);
		objects.Add(readback);
		var previousActive = RenderTexture.active;
		Camera camera = null;
		try
		{
			// the centroid of the triangle, seen from the front
			var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
			var point = renderer.transform.TransformPoint(mesh.vertices.Aggregate(Vector3.zero, (sum, v) => sum + v) / mesh.vertexCount);
			cameraObject.transform.position = point + new Vector3(0, 0, 1);
			cameraObject.transform.LookAt(point);
			camera = cameraObject.AddComponent<Camera>();
			camera.orthographic = true;
			camera.orthographicSize = 0.01f;
			camera.nearClipPlane = 0.01f;
			camera.farClipPlane = 2f;
			camera.cullingMask = 1 << RenderLayer;
			camera.clearFlags = CameraClearFlags.SolidColor;
			camera.backgroundColor = Color.magenta;
			camera.allowHDR = false;
			camera.allowMSAA = false;
			camera.targetTexture = target;
			camera.Render();

			RenderTexture.active = target;
			readback.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
			readback.Apply();
			var pixel = readback.GetPixel(2, 2);
			Assert.AreNotEqual(Color.magenta, pixel, "the renderer is not in view");
			return pixel;
		}
		finally
		{
			RenderTexture.active = previousActive;
			if (camera) camera.targetTexture = null;
			target.Release();
			Object.DestroyImmediate(target);
			renderer.gameObject.layer = previousLayer;
		}
	}

	#endregion
}
