// BRC Android port — Vulkan PSO warm-up variant list (Wave-2 T3.5, expanded by Pass 8 / P8-03).
//
// WHY THIS EXISTS
// ---------------
// On Vulkan every ForwardBase / ShadowCaster / unlit keyword permutation that
// is first seen at runtime triggers a pipeline-state-object (PSO) compile
// hitch. Without a pre-warmed variant list the first seconds on each stage
// stutter while the driver compiles DIRECTIONAL / SHADOWS_SCREEN /
// LIGHTMAP_ON+SHADOWS_SHADOWMASK / LOD_FADE_CROSSFADE / INSTANCING_ON / pure
// unlit permutations.
//
// P8-02 collapsed every duplicate shader into
// `Assets/AssetBundles/common_game_shaders/Shader/`, so this generator now
// resolves shaders EXCLUSIVELY from that folder (plus the three player-resident
// built-ins). That is what makes `common_game_shaders.manifest` a leaf: the
// ShaderVariantCollection can no longer drag a foreign bundle in as a
// dependency. A hard assertion at the end of `Generate()` re-checks it.
//
// WHAT IT GENERATES (per gameplay shader, deduplicated via Contains)
// -----------------------------------------------------------------
// * PassType.ForwardBase:
//     DIRECTIONAL
//     DIRECTIONAL + SHADOWS_SCREEN
//     DIRECTIONAL + LIGHTMAP_ON + SHADOWS_SHADOWMASK
//     DIRECTIONAL + LIGHTMAP_ON + SHADOWS_SHADOWMASK + SHADOWS_SCREEN
//   each doubled with the material's real `_BRC_EMISSION` ON/OFF state (ON only
//   if at least one material using that shader binds `_Emission`), and each
//   combination doubled again with `LOD_FADE_CROSSFADE` when the shader
//   declares it, plus `INSTANCING_ON` where the shader declares
//   `multi_compile_instancing`.
// * PassType.ShadowCaster: `SHADOWS_DEPTH`, `+ LOD_FADE_CROSSFADE`,
//   `+ INSTANCING_ON`, `+ both` — only for passes the shader really has.
// * PassType.Normal (0): every untagged pass — that covers ALL unlit / water /
//   skybox / swirl / decal / fog / blink / collectableShine / SunFlare /
//   sprite-sheet / minimap / MapPins / AlwaysVisible shaders AND the inverted
//   hull "Outline Pass 2" of the cel/collectable family — with "", 
//   `LOD_FADE_CROSSFADE` and `INSTANCING_ON` where supported.
// * Built-ins (`Standard`, `Particles/Standard Unlit`,
//   `Hidden/BRC-ScreenSpaceShadows` with `SHADOWS_SPLIT_SPHERES` /
//   `SHADOWS_SINGLE_CASCADE`).
//
// Invalid combinations throw ArgumentException from the ShaderVariant
// constructor and are skipped, so the collection stays exactly as large as the
// shaders actually support (~150-400 real variants, not thousands).
//
// USAGE
// -----
//   Menu:      Tools/Android Port/Generate Gameplay ShaderVariantCollection
//   Batchmode: unity -batchmode -nographics -quit -projectPath unity-project
//                -executeMethod GenerateStageShaderVariants.Generate
//                -logFile logs/generate-shadervariants.log
// Run BEFORE the 86-bundle rebuild (the collection is a bundle content file).
// Idempotent: re-running overwrites the same asset.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class GenerateStageShaderVariants
{
    /// <summary>The one folder every gameplay shader must live in after P8-02.</summary>
    private const string CanonicalShaderFolder = "Assets/AssetBundles/common_game_shaders/Shader";

    /// <summary>Bundle folder of the canonical shader bundle (must be a prefix of the above).</summary>
    private const string CanonicalBundleFolder = "Assets/AssetBundles/common_game_shaders/";

    /// <summary>Root of every AssetBundle source folder (used by the external-reference assert).</summary>
    private const string AllBundlesRoot = "Assets/AssetBundles/";

    private const string OutputPath = "Assets/AssetBundles/common_game_shaders/BRCGameplayShaders.shadervariants";

    private const string EmissionKeyword = "_BRC_EMISSION";

    private const string LodFadeKeyword = "LOD_FADE_CROSSFADE";

    private const string InstancingKeyword = "INSTANCING_ON";

    // ShaderLab pass detection.
    private const int PassNone = 0;
    private const int PassForwardBase = 1 << 0;
    private const int PassForwardAdd = 1 << 1;
    private const int PassShadowCaster = 1 << 2;
    private const int PassDeferred = 1 << 3;
    private const int PassNormal = 1 << 4;

    private static readonly Regex PassRegex = new Regex(@"\bPass\s*\{", RegexOptions.Compiled);

    /// <summary>One resolved gameplay shader plus the capabilities read from its source.</summary>
    private sealed class ShaderEntry
    {
        public Shader Shader;
        public string Name;
        public string Path;
        public int PassMask;
        public bool SupportsLodFade;
        public bool SupportsInstancing;
        public bool SupportsEmission;
        public int MaterialCount;

        /// <summary>
        /// Extra keyword permutations for the untagged pass. Only used by
        /// <c>Hidden/BRC-ScreenSpaceShadows</c>, whose pass is compiled with
        /// <c>multi_compile_shadowcollector</c> and therefore has the
        /// <c>SHADOWS_SPLIT_SPHERES</c> / <c>SHADOWS_SINGLE_CASCADE</c>
        /// permutations that the cascade setting picks between at runtime.
        /// </summary>
        public string[][] ExtraNormalKeywordSets;
    }

    [MenuItem("Tools/Android Port/Generate Gameplay ShaderVariantCollection")]
    public static void GenerateMenu()
    {
        Generate();
    }

    /// <summary>Batchmode entry point (also callable from other Editor scripts).</summary>
    public static void Generate()
    {
        List<ShaderEntry> entries = CollectCanonicalShaders();
        if (entries.Count == 0)
        {
            Fail("no gameplay shaders found in " + CanonicalShaderFolder +
                " — run P8-02 (DeduplicateBundleShaders) first.");
            return;
        }

        Dictionary<string, bool> emissionOn = new Dictionary<string, bool>(StringComparer.Ordinal);
        Dictionary<string, bool> emissionOff = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (ShaderEntry entry in entries)
        {
            emissionOn[entry.Name] = false;
            emissionOff[entry.Name] = false;
        }

        int scannedMaterials = ScanMaterials(entries, emissionOn, emissionOff);
        int canonicalCount = entries.Count;

        AddBuiltinShader(entries, "Hidden/BRC-ScreenSpaceShadows", PassNormal, false, false, false,
            new string[][]
            {
                new string[] { "SHADOWS_SPLIT_SPHERES" },
                new string[] { "SHADOWS_SINGLE_CASCADE" },
            });
        AddBuiltinShader(entries, "Standard", PassForwardBase | PassForwardAdd | PassShadowCaster | PassDeferred, false, false, false);
        AddBuiltinShader(entries, "Particles/Standard Unlit", PassForwardBase | PassForwardAdd | PassShadowCaster | PassDeferred, false, false, false);

        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        ShaderVariantCollection collection = new ShaderVariantCollection();
        Dictionary<string, Shader> referenced = new Dictionary<string, Shader>(StringComparer.Ordinal);

        foreach (ShaderEntry entry in entries)
        {
            int before = collection.variantCount;

            if ((entry.PassMask & PassForwardBase) != 0)
            {
                bool wantOn = entry.SupportsEmission && emissionOn[entry.Name];
                bool wantOff = !entry.SupportsEmission || emissionOff[entry.Name] || !wantOn;
                if (wantOff)
                {
                    AddForwardCombos(collection, entry, false);
                }

                if (wantOn)
                {
                    AddForwardCombos(collection, entry, true);
                }
            }

            if ((entry.PassMask & PassShadowCaster) != 0)
            {
                AddShadowCasterCombos(collection, entry);
            }

            if ((entry.PassMask & PassNormal) != 0)
            {
                AddNormalCombos(collection, entry);
            }

            if (collection.variantCount == before &&
                entry.Path.StartsWith(CanonicalShaderFolder, StringComparison.Ordinal))
            {
                // Keyword-less ForwardBase / unlit shaders (Reptile/Minimap,
                // Unlit/MarkerShineShader, ...) reject the DIRECTIONAL keyword
                // sets in AddForwardCombos and would end up with 0 variants,
                // excluded from `referenced`. Add a plain empty-keyword variant
                // so they are warmed and referenced in the SVC too.
                TryAddPlainVariant(collection, entry.Shader);
            }

            if (collection.variantCount > before)
            {
                referenced[entry.Name] = entry.Shader;
            }
        }

        int shaderCount = referenced.Count;
        int variantCount = collection.variantCount;

        Debug.Log("[BRC/Android] ShaderVariants: " + canonicalCount + " canonical gameplay shaders under " +
            CanonicalShaderFolder + " (+" + (entries.Count - canonicalCount) + " player built-ins), " +
            scannedMaterials + " materials scanned across Assets/AssetBundles/.");
        Debug.Log("[BRC/Android] ShaderVariants: built " + variantCount + " variants for " + shaderCount +
            " shaders (" + collection.shaderCount + " collection shader slots).");

        if (variantCount < 100 || variantCount > 1200)
        {
            Debug.LogWarning("[BRC/Android] ShaderVariants: variant count " + variantCount +
                " is outside the expected 150-400 band — audit the shader filter / pass detection.");
        }

        // ---- HARD ASSERT: no shader outside the canonical bundle ------------
        List<string> external = new List<string>();
        foreach (KeyValuePair<string, Shader> pair in referenced)
        {
            string path = AssetDatabase.GetAssetPath(pair.Value);
            if (string.IsNullOrEmpty(path))
            {
                // True built-in resources (`Standard`, `Particles/Standard Unlit`)
                // have no project path at all.
                continue;
            }

            if (path.StartsWith(AllBundlesRoot, StringComparison.Ordinal) &&
                !path.StartsWith(CanonicalBundleFolder, StringComparison.Ordinal))
            {
                external.Add(pair.Key + " -> " + path);
            }
        }

        if (external.Count > 0)
        {
            external.Sort(StringComparer.Ordinal);
            StringBuilder builder = new StringBuilder();
            builder.Append("[BRC/Android] ShaderVariants FAILED: ").Append(external.Count)
                .Append(" referenced shader(s) live outside ").Append(CanonicalBundleFolder)
                .Append(" — common_game_shaders would gain external bundle dependencies:");
            for (int i = 0; i < external.Count; i++)
            {
                builder.Append("\n  ").Append(external[i]);
            }

            Fail(builder.ToString());
            return;
        }

        Debug.Log("[BRC/Android] ShaderVariants: external-bundle assert PASSED — 0 of the " +
            referenced.Count + " referenced shaders live outside " + CanonicalBundleFolder + ".");

        if (AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(OutputPath) != null)
        {
            AssetDatabase.DeleteAsset(OutputPath);
        }

        AssetDatabase.CreateAsset(collection, OutputPath);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        ShaderVariantCollection verify = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(OutputPath);
        if (verify == null)
        {
            Fail("could not reload " + OutputPath + " after CreateAsset.");
            return;
        }

        Debug.Log("[BRC/Android] ShaderVariants OK: " + OutputPath + " (" + verify.variantCount +
            " variants, " + verify.shaderCount + " shaders) — ships inside common_game_shaders, zero new bundle names.");
    }

    /// <summary>
    /// Every gameplay shader that lives in <see cref="CanonicalShaderFolder"/>,
    /// with its declared pass types and optional keyword support read from the
    /// shader source (comments stripped so a documented keyword does not count).
    /// </summary>
    private static List<ShaderEntry> CollectCanonicalShaders()
    {
        List<ShaderEntry> entries = new List<ShaderEntry>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        string[] guids = AssetDatabase.FindAssets("t:Shader", new[] { CanonicalShaderFolder });
        for (int i = 0; i < guids.Length; i++)
        {
            string path = AssetDatabase.GUIDToAssetPath(guids[i]);
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null)
            {
                Debug.LogWarning("[BRC/Android] ShaderVariants: could not load shader at " + path + ", skipping.");
                continue;
            }

            string name = shader.name;
            if (!IsGameplayShader(name))
            {
                continue;
            }

            if (!seen.Add(name))
            {
                Debug.LogWarning("[BRC/Android] ShaderVariants: duplicate canonical shader name '" + name +
                    "' at " + path + " — P8-02 dedupe must guarantee one asset per name.");
                continue;
            }

            string source = StripComments(File.ReadAllText(path));
            ShaderEntry entry = new ShaderEntry
            {
                Shader = shader,
                Name = name,
                Path = path,
                PassMask = DetectPassMask(source),
                SupportsLodFade = source.IndexOf("multi_compile _ " + LodFadeKeyword, StringComparison.Ordinal) >= 0,
                SupportsInstancing = source.IndexOf("multi_compile_instancing", StringComparison.Ordinal) >= 0,
                SupportsEmission = source.IndexOf("multi_compile_local _ " + EmissionKeyword, StringComparison.Ordinal) >= 0,
            };

            // Surface shaders have no literal `Pass { }` block in ShaderLab:
            // Unity generates them from the `#pragma surface` declaration, and
            // it always emits a ForwardBase plus a ShadowCaster pass. Without
            // this the four Standard-based surface shaders would get zero
            // variants.
            if (entry.PassMask == PassNone &&
                source.IndexOf("#pragma surface", StringComparison.Ordinal) >= 0)
            {
                entry.PassMask = PassForwardBase | PassShadowCaster;
            }

            if (entry.PassMask == PassNone)
            {
                Debug.LogWarning("[BRC/Android] ShaderVariants: no usable pass detected in '" + name + "' (" + path + ").");
                continue;
            }

            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>
    /// Reads the live `_BRC_EMISSION` state of every bundle material so the
    /// collection only ships the emission permutations that actually occur.
    /// Returns the number of materials inspected.
    /// </summary>
    private static int ScanMaterials(
        List<ShaderEntry> entries,
        Dictionary<string, bool> emissionOn,
        Dictionary<string, bool> emissionOff)
    {
        Dictionary<string, ShaderEntry> byName = new Dictionary<string, ShaderEntry>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; i++)
        {
            byName[entries[i].Name] = entries[i];
        }

        int scanned = 0;
        string[] guids = AssetDatabase.FindAssets("t:Material");
        for (int i = 0; i < guids.Length; i++)
        {
            string path = AssetDatabase.GUIDToAssetPath(guids[i]);
            if (string.IsNullOrEmpty(path) || !path.StartsWith(AllBundlesRoot, StringComparison.Ordinal))
            {
                continue;
            }

            Material material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null || material.shader == null)
            {
                continue;
            }

            ShaderEntry entry;
            if (!byName.TryGetValue(material.shader.name, out entry))
            {
                continue;
            }

            scanned++;
            entry.MaterialCount++;

            bool hasEmissionTexture = material.HasProperty("_Emission") && material.GetTexture("_Emission") != null;
            bool keywordOn = material.IsKeywordEnabled(EmissionKeyword);
            if (hasEmissionTexture || keywordOn)
            {
                emissionOn[entry.Name] = true;
            }
            else
            {
                emissionOff[entry.Name] = true;
            }
        }

        return scanned;
    }

    /// <summary>Adds a player-resident (non-bundle) shader resolved through Shader.Find.</summary>
    private static void AddBuiltinShader(
        List<ShaderEntry> entries,
        string name,
        int passMask,
        bool supportsLodFade,
        bool supportsInstancing,
        bool supportsEmission,
        string[][] extraNormalKeywordSets = null)
    {
        Shader shader = Shader.Find(name);
        if (shader == null)
        {
            Debug.LogWarning("[BRC/Android] ShaderVariants: built-in shader '" + name + "' not found, skipping.");
            return;
        }

        entries.Add(new ShaderEntry
        {
            Shader = shader,
            Name = name,
            Path = string.Empty,
            PassMask = passMask,
            SupportsLodFade = supportsLodFade,
            SupportsInstancing = supportsInstancing,
            SupportsEmission = supportsEmission,
            ExtraNormalKeywordSets = extraNormalKeywordSets,
        });
    }

    private static void AddForwardCombos(ShaderVariantCollection collection, ShaderEntry entry, bool withEmission)
    {
        string[][] bases = new string[][]
        {
            new string[] { "DIRECTIONAL" },
            new string[] { "DIRECTIONAL", "SHADOWS_SCREEN" },
            new string[] { "DIRECTIONAL", "LIGHTMAP_ON", "SHADOWS_SHADOWMASK" },
            new string[] { "DIRECTIONAL", "LIGHTMAP_ON", "SHADOWS_SHADOWMASK", "SHADOWS_SCREEN" },
        };

        for (int i = 0; i < bases.Length; i++)
        {
            string[] state = WithKeyword(bases[i], withEmission ? EmissionKeyword : null);
            TryAdd(collection, entry.Shader, PassType.ForwardBase, state);

            if (entry.SupportsLodFade)
            {
                TryAdd(collection, entry.Shader, PassType.ForwardBase, WithKeyword(state, LodFadeKeyword));
            }

            if (entry.SupportsInstancing)
            {
                TryAdd(collection, entry.Shader, PassType.ForwardBase, WithKeyword(state, InstancingKeyword));
                if (entry.SupportsLodFade)
                {
                    TryAdd(collection, entry.Shader, PassType.ForwardBase, WithKeyword(state, LodFadeKeyword, InstancingKeyword));
                }
            }
        }
    }

    private static void AddShadowCasterCombos(ShaderVariantCollection collection, ShaderEntry entry)
    {
        string[] baseState = new string[] { "SHADOWS_DEPTH" };
        TryAdd(collection, entry.Shader, PassType.ShadowCaster, baseState);

        if (entry.SupportsLodFade)
        {
            TryAdd(collection, entry.Shader, PassType.ShadowCaster, WithKeyword(baseState, LodFadeKeyword));
        }

        if (entry.SupportsInstancing)
        {
            TryAdd(collection, entry.Shader, PassType.ShadowCaster, WithKeyword(baseState, InstancingKeyword));
            if (entry.SupportsLodFade)
            {
                TryAdd(collection, entry.Shader, PassType.ShadowCaster, WithKeyword(baseState, LodFadeKeyword, InstancingKeyword));
            }
        }
    }

    /// <summary>
    /// PassType.Normal (0): every pass WITHOUT a `LightMode` tag. On this
    /// project that is the entire unlit/water/skybox/swirl/decal/fog/blink/
    /// billboard family plus the inverted-hull outline pass of the cel shaders.
    /// </summary>
    private static void AddNormalCombos(ShaderVariantCollection collection, ShaderEntry entry)
    {
        string[] empty = new string[0];
        TryAdd(collection, entry.Shader, PassType.Normal, empty);

        if (entry.SupportsLodFade)
        {
            TryAdd(collection, entry.Shader, PassType.Normal, new string[] { LodFadeKeyword });
        }

        if (entry.SupportsInstancing)
        {
            TryAdd(collection, entry.Shader, PassType.Normal, new string[] { InstancingKeyword });
            if (entry.SupportsLodFade)
            {
                TryAdd(collection, entry.Shader, PassType.Normal, new string[] { LodFadeKeyword, InstancingKeyword });
            }
        }

        if (entry.ExtraNormalKeywordSets != null)
        {
            for (int i = 0; i < entry.ExtraNormalKeywordSets.Length; i++)
            {
                TryAdd(collection, entry.Shader, PassType.Normal, entry.ExtraNormalKeywordSets[i]);
            }
        }
    }

    private static string[] WithKeyword(string[] keywords, params string[] extra)
    {
        int count = 0;
        for (int i = 0; i < extra.Length; i++)
        {
            if (!string.IsNullOrEmpty(extra[i]))
            {
                count++;
            }
        }

        if (count == 0)
        {
            return keywords;
        }

        string[] result = new string[keywords.Length + count];
        Array.Copy(keywords, result, keywords.Length);
        int index = keywords.Length;
        for (int i = 0; i < extra.Length; i++)
        {
            if (!string.IsNullOrEmpty(extra[i]))
            {
                result[index++] = extra[i];
            }
        }

        return result;
    }

    private static void TryAdd(ShaderVariantCollection collection, Shader shader, PassType pass, string[] keywords)
    {
        ShaderVariantCollection.ShaderVariant variant;
        try
        {
            variant = new ShaderVariantCollection.ShaderVariant(shader, pass, keywords);
        }
        catch (ArgumentException)
        {
            // Pass type / keyword combination not supported by this shader.
            return;
        }

        if (!collection.Contains(variant))
        {
            collection.Add(variant);
        }
    }

    /// <summary>
    /// Fallback for keyword-less shaders whose ForwardBase keyword combos all
    /// fail (Reptile/Minimap, Unlit/MarkerShineShader, ...). Tries an
    /// empty-keyword variant on ForwardBase first, then on Normal.
    /// </summary>
    private static void TryAddPlainVariant(ShaderVariantCollection collection, Shader shader)
    {
        int before = collection.variantCount;
        try
        {
            ShaderVariantCollection.ShaderVariant forward = new ShaderVariantCollection.ShaderVariant(
                shader, PassType.ForwardBase, Array.Empty<string>());
            if (!collection.Contains(forward))
            {
                collection.Add(forward);
            }

            if (collection.variantCount > before)
            {
                return;
            }
        }
        catch (ArgumentException)
        {
            // Shader has no ForwardBase pass — fall through to Normal.
        }

        try
        {
            ShaderVariantCollection.ShaderVariant normal = new ShaderVariantCollection.ShaderVariant(
                shader, PassType.Normal, Array.Empty<string>());
            if (!collection.Contains(normal))
            {
                collection.Add(normal);
            }
        }
        catch (ArgumentException)
        {
            // Neither ForwardBase nor Normal accepts an empty keyword set.
        }
    }

    /// <summary>
    /// Gameplay shader filter. `Standard Triplanar` and
    /// `ProBuilder/Standard Vertex Color` are named explicitly because they are
    /// the two bundle shaders outside the Reptile / Easy Decal / Unlit /
    /// Shader Forge / Custom families (they are `Standard`-based surface
    /// shaders used by stage rock/concrete and ProBuilder preview meshes).
    /// Graphy debug graphs are deliberately excluded (dev-only tooling).
    /// </summary>
    private static bool IsGameplayShader(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (name == "Standard Triplanar" || name == "ProBuilder/Standard Vertex Color")
        {
            return true;
        }

        if (name.StartsWith("Reptile/", StringComparison.Ordinal))
        {
            return true;
        }

        if (name.StartsWith("Easy Decal/", StringComparison.Ordinal) || name.StartsWith("EasyDecal/", StringComparison.Ordinal))
        {
            return true;
        }

        if (name.StartsWith("Unlit/", StringComparison.Ordinal))
        {
            return true;
        }

        if (name.IndexOf("Shader Forge", StringComparison.Ordinal) >= 0)
        {
            return true;
        }

        if (name.StartsWith("Custom/", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>Removes `//` and `/* */` comments so keyword/pragma scans cannot match prose.</summary>
    private static string StripComments(string source)
    {
        StringBuilder builder = new StringBuilder(source.Length);
        bool lineComment = false;
        bool blockComment = false;
        bool inString = false;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            char next = (i + 1 < source.Length) ? source[i + 1] : '\0';
            if (lineComment)
            {
                if (c == '\n')
                {
                    lineComment = false;
                    builder.Append(c);
                }

                continue;
            }

            if (blockComment)
            {
                if (c == '*' && next == '/')
                {
                    blockComment = false;
                    i++;
                }

                continue;
            }

            if (inString)
            {
                builder.Append(c);
                if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '/' && next == '/')
            {
                lineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                blockComment = true;
                i++;
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>Bitmap of the pass types a ShaderLab source declares.</summary>
    private static int DetectPassMask(string source)
    {
        int mask = PassNone;
        int index = 0;
        while (index < source.Length)
        {
            Match match = PassRegex.Match(source, index);
            if (!match.Success)
            {
                break;
            }

            int open = match.Index + match.Length - 1;
            int close = FindMatchingBrace(source, open);
            if (close < 0)
            {
                break;
            }

            string body = source.Substring(open, close - open + 1);
            if (body.IndexOf("\"LightMode\"", StringComparison.Ordinal) < 0)
            {
                mask |= PassNormal;
            }
            else if (body.IndexOf("\"ForwardBase\"", StringComparison.Ordinal) >= 0)
            {
                mask |= PassForwardBase;
            }
            else if (body.IndexOf("\"ForwardAdd\"", StringComparison.Ordinal) >= 0)
            {
                mask |= PassForwardAdd;
            }
            else if (body.IndexOf("\"ShadowCaster\"", StringComparison.Ordinal) >= 0)
            {
                mask |= PassShadowCaster;
            }
            else if (body.IndexOf("\"Deferred\"", StringComparison.Ordinal) >= 0)
            {
                mask |= PassDeferred;
            }

            index = close + 1;
        }

        return mask;
    }

    private static int FindMatchingBrace(string source, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static void Fail(string message)
    {
        Debug.LogError("[BRC/Android] ShaderVariants FAILED: " + message);
        if (Application.isBatchMode)
        {
            EditorApplication.Exit(1);
        }

        throw new InvalidOperationException(message);
    }
}
