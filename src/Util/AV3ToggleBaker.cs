#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace d4rkpl4y3r.AV3ToggleUtil.Util
{
    /// <summary>
    /// Bakes the animated values of an <see cref="AnimationClip"/> into the live avatar: every curve is
    /// evaluated at a fixed time and written to the object and property the binding resolves to -
    /// component fields &amp; serialized properties ("m_LocalPosition.x", "m_Enabled", the GameObject's
    /// "m_IsActive"...), renderer material slots as serialized assignments, and shader property curves
    /// ("_Color" &amp; co.) onto the material assets themselves (material property blocks aren't
    /// serialized, so they can't hold baked values).
    ///
    /// Writing a value onto a material affects every renderer using that material, so before applying,
    /// the materials a property curve would write to are checked for conflicts. A material is safe when
    /// (a) the only renderers on the avatar using it are ones the clip targets, and (b) none of the
    /// clip's renderers swaps its materials in the same clip (a swap could orphan or re-target the
    /// baked value), and (c) the target object actually lives in a git repo. Unsafe materials,
    /// bindings outside a git repo (untracked targets &amp; swap-in materials), and bindings that can't be
    /// applied at all (unresolvable path, missing property, unsupported object reference...) are gathered
    /// into a popup where the user can cancel, skip just the conflicts, or override everything anyway.
    /// </summary>
    public static class AV3ToggleBaker
    {
        /// <summary>The time values are evaluated at during a bake. The manager passes its sample time
        /// into <see cref="ApplyToAvatar"/>, which stores it here for the write helpers.</summary>
        private static float BakeTime;

        /// <summary>One cached SerializedObject wrapper per write target during a bake. Multiple bindings
        /// can write to properties of the same component (e.g. two constraint source weights), and every
        /// write must go through the same wrapper: creating a fresh wrapper per write re-snapshots the
        /// native serialized state and discards the edits a previous wrapper hasn't applied yet (only
        /// the last binding would survive). Applied once per object after all bindings are written.</summary>
        private static Dictionary<UnityEngine.Object, SerializedObject> _bakeSerialized;

        /// <summary>How conflicts (if any) are resolved in the bake popup; Cancel writes nothing.</summary>
        public enum BakeDecision
        {
            SkipConflicts,
            OverrideAnyway,
            Cancel,
        }

        /// <summary>Outcome of one applied bake.</summary>
        public struct BakeResult
        {
            public int Applied;
            public int Skipped;
        }

        /// <summary>
        /// Bake the clip into the avatar at the given time. When bindings are unsafe or unappliable a
        /// popup asks how to proceed first; a clean analysis applies straight away. Every successful bake
        /// is one undo group and reports its applied/skipped counts to the console.
        /// </summary>
        public static void ApplyToAvatar(AnimationClip clip, float time, Transform avatarRoot)
        {
            if (clip == null || avatarRoot == null)
                return;

            BakeTime = time;
            var analysis = Analyze(clip, time, avatarRoot);
            var onResult = new Action<BakeResult>(result =>
                Debug.Log($"[AV3 Toggle Bake] '{clip.name}' baked into '{avatarRoot.name}': " +
                          $"applied {result.Applied}, skipped {result.Skipped} " +
                          $"({analysis.UnsafeMaterials.Count} unsafe material(s), " +
                          $"{analysis.UntrackedBindings.Count} untracked binding(s), " +
                          $"{analysis.FailedBindings.Count} unappliable binding(s))."));

            if (!analysis.AnyProblem)
            {
                onResult.Invoke(Bake(clip, avatarRoot, analysis, BakeDecision.OverrideAnyway));
                return;
            }

            AV3ToggleBakerPopup.Show(clip.name, analysis, decision =>
            {
                if (decision != BakeDecision.Cancel)
                    onResult.Invoke(Bake(clip, avatarRoot, analysis, decision));
            });
        }

        // ---------------------------------------------------------------------------------------------
        // Analysis
        // ---------------------------------------------------------------------------------------------

        /// <summary>One curve/object-reference binding of the clip, resolved against the avatar.</summary>
        internal sealed class ParsedBinding
        {
            public EditorCurveBinding Binding;
            public UnityEngine.Component SourceTarget; // resolved binding target before retargeting (component or transform)
            public Renderer SourceRenderer; // renderer a shader property/swap binding belongs to (may equal WriteTarget)
            public UnityEngine.Material Material; // resolved material for shader property curves
            public UnityEngine.Object WriteTarget; // where the value will be written (component, GameObject or material)
            public SerializedProperty SerializedProperty;
            public bool IsObjectReference;
            public bool IsMaterialSwap; // m_Materials.Array.data[i]
            public int SwapSlot;
            public UnityEngine.Object ObjectValue; // evaluated object reference value
            public string Failure; // why the binding can't be applied (null = applicable)
        }

        /// <summary>A material property curves would write to, but whose users make it unsafe.</summary>
        public sealed class UnsafeMaterial
        {
            public UnityEngine.Material Material;
            public readonly List<string> Properties = new();
            public readonly List<string> Reasons = new();
        }

        /// <summary>One un-git-tracked binding: which binding it is (path -&gt; property) and why it's
        /// untracked (scene file, material asset, swapped-in asset outside a repo...). A binding can be
        /// flagged once per failing check, so several entries may share the same description.</summary>
        public sealed class UntrackedTargets
        {
            public readonly string Description;
            public readonly string Reason;

            public UntrackedTargets(string description, string reason)
            {
                Description = description;
                Reason = reason;
            }
        }

        /// <summary>A binding that can't be applied at all.</summary>
        public sealed class FailedBinding
        {
            public string Description;
            public string Reason;
        }

        /// <summary>Analyzed clip: all bindings + the conflicts &amp; failures found for the popup.</summary>
        public sealed class Analysis
        {
            internal readonly List<ParsedBinding> Bindings = new();
            public readonly List<UnsafeMaterial> UnsafeMaterials = new();
            public readonly List<UntrackedTargets> UntrackedBindings = new();
            public readonly List<FailedBinding> FailedBindings = new();
            public bool AnyProblem => UnsafeMaterials.Count > 0 || UntrackedBindings.Count > 0 || FailedBindings.Count > 0;
        }

        private static Analysis Analyze(AnimationClip clip, float time, Transform avatarRoot)
        {
            var analysis = new Analysis();

            // float curves: component fields, booleans, or shader properties on the target's materials
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                AddParsed(analysis, ParseCurveBinding(clip, time, avatarRoot, binding));

            // object reference curves: material swaps only for now
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                AddParsed(analysis, ParseObjectReferenceBinding(clip, time, avatarRoot, binding));

            DetectMaterialConflicts(analysis);
            DetectGitConflicts(analysis);
            return analysis;
        }

        // ---------------------------------------------------------------------------------------------
        // Git tracking detection
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// Bindings whose edits can't be reverted through git: component/GameObject bindings (and the
        /// renderers a material swap writes onto, which is the serialized m_Materials array in the
        /// scene) outside a git repo's scene file, shader property bindings whose target material asset
        /// is outside one, and material swap bindings whose incoming material asset is outside one.
        /// A binding can fail several of these at once; all reasons are collected.
        /// </summary>
        private static void DetectGitConflicts(Analysis analysis)
        {
            foreach (var binding in analysis.Bindings)
            {
                if (binding.Failure != null)
                    continue; // unappliable bindings are reported separately
                var target = binding.WriteTarget as UnityEngine.Object;
                if (target == null)
                    continue;

                if (binding.Material != null)
                {
                    // the baked value lands on the material asset: is that asset inside a repo?
                    if (GetRepoRootForAsset(AssetDatabase.GetAssetPath(binding.Material)) == null)
                        analysis.UntrackedBindings.Add(new UntrackedTargets(DescribeBinding(binding.Binding),
                            $"the target material '{binding.Material.name}' is not in a git repo"));
                    continue; // only the material asset is modified here, no scene write happens
                }

                if (binding.IsMaterialSwap && binding.ObjectValue is UnityEngine.Material swapAsset)
                {
                    // the swap references another material: that asset should be versioned too
                    if (GetRepoRootForAsset(AssetDatabase.GetAssetPath(swapAsset)) == null)
                        analysis.UntrackedBindings.Add(new UntrackedTargets(DescribeBinding(binding.Binding),
                            $"the swapped-in material '{swapAsset.name}' is not in a git repo"));
                }

                // every other write (components, GameObjects, and the m_Materials array a swap writes
                // onto the renderer) lands in the scene file: that's what gets modified, so it needs
                // its own repo check on top of any asset checks above
                var scenePath = GetSceneFilePath(target);
                if (scenePath != null && AV3Helper.GetGitRepoRoot(scenePath) == null)
                    analysis.UntrackedBindings.Add(new UntrackedTargets(DescribeBinding(binding.Binding),
                        $"the scene file '{System.IO.Path.GetFileName(scenePath)}' is not in a git repo"));
            }
        }

        /// <summary>Path of the scene file the written object lives in, null when the object isn't a
        /// scene one (materials, assets...). Swaps write onto a renderer (a Component), whose
        /// GameObject sits in the scene file.</summary>
        private static string GetSceneFilePath(UnityEngine.Object target)
        {
            if (target is Component component)
                return component.gameObject.scene.path;
            if (target is GameObject gameObject)
                return gameObject.scene.path;
            return null;
        }

        /// <summary>Root of the git repo containing the given asset path (never above the project root),
        /// null when it isn't in one. Results cached per analysis.</summary>
        private static Dictionary<string, string> _repoRootCache = new();

        private static string GetRepoRootForAsset(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return null;
            if (_repoRootCache.TryGetValue(assetPath, out var cached))
                return cached;
            var repoRoot = AV3Helper.ResolveAssetRepoInfo(assetPath).repoRoot;
            _repoRootCache[assetPath] = repoRoot;
            return repoRoot;
        }

        /// <summary>The (cached) SerializedObject that wraps a write target for this bake. Each distinct
        /// object gets exactly one wrapper so its property edits accumulate across bindings. Falls back
        /// to a throw-away wrapper when no bake is running (shouldn't happen during a bake).</summary>
        private static SerializedObject GetBakeSerialized(UnityEngine.Object target)
        {
            if (_bakeSerialized == null)
                return new SerializedObject(target);
            if (!_bakeSerialized.TryGetValue(target, out var serialized))
            {
                serialized = new SerializedObject(target);
                _bakeSerialized[target] = serialized;
            }
            return serialized;
        }

        private static ParsedBinding ParseCurveBinding(AnimationClip clip, float time, Transform avatarRoot, EditorCurveBinding binding)
        {
            var parsed = new ParsedBinding { Binding = binding };

            if (AnimationUtility.GetEditorCurve(clip, binding) is not { length: > 0 })
            {
                parsed.Failure = "the curve is empty";
                return parsed;
            }

            var target = ResolveBindingTarget(avatarRoot, binding);
            if (target == null)
            {
                parsed.Failure = "couldn't resolve a matching object on the avatar";
                return parsed;
            }
            parsed.SourceTarget = target;

            if (IsShaderPropertyBinding(binding.propertyName))
            {
                if (target is not Renderer renderer)
                {
                    parsed.Failure = $"shader property '{binding.propertyName}' needs a renderer target, but '{target.name}' is a {target.GetType().Name}";
                    return parsed;
                }

                var materials = renderer.sharedMaterials; // cached: the property returns a copy per access
                var shaderProperty = GetShaderPropertyName(binding.propertyName);
                UnityEngine.Material match = null;
                for (int i = 0; i < materials.Length; i++)
                {
                    if (materials[i] != null && materials[i].HasProperty(shaderProperty))
                    {
                        match = materials[i];
                        break;
                    }
                }

                if (match == null)
                {
                    parsed.Failure = $"no material on '{target.name}' has the shader property '{shaderProperty}'";
                    return parsed;
                }

                parsed.Material = match;
                parsed.WriteTarget = match;
                parsed.SourceRenderer = renderer;
                return parsed;
            }

            ResolveComponentProperty(parsed, target, binding);
            return parsed;
        }

        private static ParsedBinding ParseObjectReferenceBinding(AnimationClip clip, float time, Transform avatarRoot, EditorCurveBinding binding)
        {
            var parsed = new ParsedBinding
            {
                Binding = binding,
                IsObjectReference = true,
            };

            if (!AV3Helper.IsMaterialSwapBinding(binding))
            {
                parsed.Failure = "only material swap bindings (m_Materials) are supported, this object reference isn't handled";
                return parsed;
            }
            parsed.IsMaterialSwap = true; // marked before value evaluation so failures attribute to the swap

            var open = binding.propertyName.IndexOf('[');
            var close = binding.propertyName.IndexOf(']');
            parsed.SwapSlot = open >= 0 && close > open && int.TryParse(binding.propertyName.Substring(open + 1, close - open - 1), out var slot)
                ? slot
                : 0;

            if (ResolveBindingTarget(avatarRoot, binding) is not Renderer renderer || renderer == null)
            {
                parsed.Failure = "couldn't resolve the swapping renderer on the avatar";
                return parsed;
            }

            parsed.WriteTarget = renderer;
            parsed.SourceTarget = renderer;
            parsed.SourceRenderer = renderer;

            parsed.ObjectValue = EvaluateObjectReference(clip, binding, time);
            if (parsed.ObjectValue == null)
            {
                parsed.Failure = "the object reference curve evaluated to no value at this time";
                return parsed;
            }

            var serialized = new SerializedObject(renderer);
            var materials = serialized.FindProperty("m_Materials");
            if (materials == null || !materials.isArray)
                parsed.Failure = $"'{renderer.name}' has no serialized material array";
            return parsed;
        }

        /// <summary>Resolve a float curve's target: a serialized object whose full property path can be
        /// written at bake time. The binding target itself may be a component ("m_LocalPosition.x", "m_Enabled")
        /// or a GameObject ("m_IsActive"); the serialized root is always the object, the full property path
        /// is kept for the write.</summary>
        private static void ResolveComponentProperty(ParsedBinding parsed, UnityEngine.Component target, EditorCurveBinding binding)
        {
            // the GameObject "m_IsActive" lives on the transform's GameObject, everything else is on the
            // component bound to the path itself
            SerializedObject serialized;
            UnityEngine.Object serializedTarget = target;
            string propertyPath = binding.propertyName;
            if (propertyPath == "m_IsActive")
            {
                serializedTarget = target.gameObject;
                propertyPath = "m_IsActive";
            }

            serialized = new SerializedObject(serializedTarget);
            var property = serialized.FindProperty(propertyPath);
            if (property == null || string.IsNullOrEmpty(property.propertyPath))
            {
                parsed.Failure = $"'{serializedTarget.name}' has no serializable property '{propertyPath}'";
                return;
            }

            parsed.SerializedProperty = property;
            parsed.WriteTarget = serializedTarget;
        }

        /// <summary>Add a parsed binding to the analysis, converting its failure (if any) into a
        /// human-readable failed binding entry for the popup.</summary>
        private static void AddParsed(Analysis analysis, ParsedBinding binding)
        {
            analysis.Bindings.Add(binding);
            if (binding.Failure == null)
                return;

            analysis.FailedBindings.Add(new FailedBinding
            {
                Description = DescribeBinding(binding.Binding),
                Reason = binding.Failure,
            });
        }

        private static string DescribeBinding(EditorCurveBinding binding)
        {
            var path = string.IsNullOrEmpty(binding.path) ? "(root)" : binding.path;
            return $"{path} -> {binding.propertyName}";
        }

        /// <summary>Prefix this package's material animation clips use for shader property curves
        /// (e.g. "material._Color", optionally with ".r"/".x" component suffixes).</summary>
        private const string MaterialPropertyPrefix = "material.";

        /// <summary>Whether a curve's property name is a shader property the animation routes into a
        /// material instead of a transform/GameObject field. Covers both the plain shader property
        /// convention ("_Color", "_BaseMap") and this package's "material.PROPERTYNAME" convention
        /// (with optional ".r"/".x" component suffixes).</summary>
        private static bool IsShaderPropertyBinding(string propertyName)
        {
            if (string.IsNullOrEmpty(propertyName))
                return false;
            if (propertyName.StartsWith(MaterialPropertyPrefix))
                return propertyName.Length > MaterialPropertyPrefix.Length;
            return propertyName.Length > 1 && propertyName[0] == '_';
        }

        /// <summary>The plain shader property name for a curve binding, e.g. "material._Color" and
        /// "material._Color.r" both resolve to "_Color", "_BaseMap_ST" stays as-is.</summary>
        private static string GetShaderPropertyName(string propertyName)
        {
            string name = propertyName;
            if (!string.IsNullOrEmpty(name) && name.StartsWith(MaterialPropertyPrefix))
                name = name.Substring(MaterialPropertyPrefix.Length);

            int dotIndex = name.LastIndexOf('.');
            if (dotIndex > 0)
            {
                string suffix = name.Substring(dotIndex + 1);
                if (suffix.Length == 1 && "rgbaxyzw".Contains(suffix[0]))
                    name = name.Substring(0, dotIndex);
            }

            return name;
        }

        // ---------------------------------------------------------------------------------------------
        // Material conflict detection
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// For every material the shader property curves would write to, check the safety rules:
        /// (a) all renderers among the avatar's that use the material are ones the clip targets, and
        /// (b) none of the bindings' target renderers swaps materials in the same clip.
        /// </summary>
        private static void DetectMaterialConflicts(Analysis analysis)
        {
            // materials written to, with the property names that write to them
            var writtenProperties = new Dictionary<UnityEngine.Material, List<string>>();
            // renderers whose material the binding belongs to, for the swap rule & the user rule
            var targetRenderers = new Dictionary<UnityEngine.Material, HashSet<int>>();
            var swappingRendererIds = new HashSet<int>();

            foreach (var binding in analysis.Bindings)
            {
                if (binding.SourceRenderer != null)
                {
                    if (binding.IsMaterialSwap)
                        swappingRendererIds.Add(binding.SourceRenderer.GetInstanceID());
                }

                if (binding.Material == null)
                    continue;

                if (!writtenProperties.TryGetValue(binding.Material, out var properties))
                {
                    properties = new List<string>();
                    writtenProperties[binding.Material] = properties;
                }
                if (!properties.Contains(binding.Binding.propertyName))
                    properties.Add(binding.Binding.propertyName);

                if (!targetRenderers.TryGetValue(binding.Material, out var ids))
                {
                    ids = new HashSet<int>();
                    targetRenderers[binding.Material] = ids;
                }
                if (binding.SourceRenderer != null)
                    ids.Add(binding.SourceRenderer.GetInstanceID());
            }

            if (writtenProperties.Count == 0)
                return;

            // (a): every renderer using a written-to material among the avatar's must be clip-targeted
            var sceneRenderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            var externalUsers = new Dictionary<UnityEngine.Material, List<string>>();

            // (b) is applied per material through the renderers the binding targets

            var materialTargets = new Dictionary<UnityEngine.Material, HashSet<int>>();
            foreach (var binding in analysis.Bindings)
            {
                if (binding.Material == null || binding.SourceRenderer == null)
                    continue;
                if (!materialTargets.TryGetValue(binding.Material, out var ids))
                {
                    ids = new HashSet<int>();
                    materialTargets[binding.Material] = ids;
                }
                ids.Add(binding.SourceRenderer.GetInstanceID());
            }

            foreach (var renderer in sceneRenderers)
            {
                if (renderer == null || EditorUtility.IsPersistent(renderer.gameObject))
                    continue; // skip assets/prefab copies, only the scene's live avatar counts
                var rendererId = renderer.GetInstanceID();
                var materials = renderer.sharedMaterials; // cache-friendly single copy per renderer
                for (int i = 0; i < materials.Length; i++)
                {
                    if (materials[i] == null || !writtenProperties.ContainsKey(materials[i]))
                        continue;
                    if (materialTargets.TryGetValue(materials[i], out var targets) && targets.Contains(rendererId))
                        continue;
                    if (!externalUsers.TryGetValue(materials[i], out var users))
                    {
                        users = new List<string>();
                        externalUsers[materials[i]] = users;
                    }
                    if (!users.Contains(renderer.name))
                        users.Add(renderer.name);
                }
            }

            foreach (var entry in writtenProperties)
            {
                var material = entry.Key;
                var conflict = new UnsafeMaterial { Material = material };
                conflict.Properties.AddRange(entry.Value);

                if (externalUsers.TryGetValue(material, out var users) && users.Count > 0)
                    conflict.Reasons.Add($"also used by: {JoinNames(users)}");

                if (materialTargets.TryGetValue(material, out var targetIds))
                {
                    foreach (var id in targetIds)
                    {
                        if (!swappingRendererIds.Contains(id))
                            continue;
                        conflict.Reasons.Add("one of the target renderers swaps materials in this clip");
                        break;
                    }
                }

                if (conflict.Reasons.Count > 0)
                    analysis.UnsafeMaterials.Add(conflict);
            }
        }

        private static string JoinNames(List<string> names)
        {
            const int max = 5;
            var text = string.Join(", ", names.GetRange(0, Math.Min(names.Count, max)));
            if (names.Count > max)
                text += $" (+{names.Count - max} more)";
            return text;
        }

        // ---------------------------------------------------------------------------------------------
        // Bake
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// Write the analyzed values onto the avatar in one undo group, honoring the conflict decision:
        /// failed bindings are always skipped; <see cref="BakeDecision.SkipConflicts"/> additionally skips
        /// writes to unsafe materials, <see cref="BakeDecision.OverrideAnyway"/> writes everything.
        /// </summary>
        private static BakeResult Bake(AnimationClip clip, Transform avatarRoot, Analysis analysis, BakeDecision decision)
        {
            var result = new BakeResult();
            var unsafeMaterials = new HashSet<UnityEngine.Material>();
            foreach (var conflict in analysis.UnsafeMaterials)
                unsafeMaterials.Add(conflict.Material);
            var untrackedBindings = new HashSet<string>();
            foreach (var untracked in analysis.UntrackedBindings)
                untrackedBindings.Add(untracked.Description);

            Undo.SetCurrentGroupName("Bake Toggle Animation To Avatar");
            var undoGroup = Undo.GetCurrentGroup();
            _bakeSerialized = new Dictionary<UnityEngine.Object, SerializedObject>();

            foreach (var binding in analysis.Bindings)
            {
                if (binding.Failure != null)
                {
                    result.Skipped++; // reported in the popup / log already
                    continue;
                }

                if (decision == BakeDecision.SkipConflicts &&
                    (binding.Material != null && unsafeMaterials.Contains(binding.Material) ||
                     untrackedBindings.Contains(DescribeBinding(binding.Binding))))
                {
                    result.Skipped++;
                    continue;
                }

                if (WriteBinding(clip, binding))
                    result.Applied++;
                else
                    result.Skipped++;
            }

            // flush one shared SerializedObject per written target so all property edits of an object
            // land together (edits never applied by a wrapper would be lost with it)
            if (_bakeSerialized != null)
            {
                foreach (var serialized in _bakeSerialized.Values)
                {
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(serialized.targetObject);
                }
                _bakeSerialized = null;
            }

            Undo.CollapseUndoOperations(undoGroup);

            // unappliable bindings normally reach the user through the pre-bake popup; if a bake still
            // ran (clean analysis or Override Anyway) but bindings failed at write time, surface it
            if (result.Skipped > 0 && analysis.FailedBindings.Count > 0)
            {
                var notes = new List<string>();
                foreach (var failed in analysis.FailedBindings)
                    notes.Add($"{failed.Description}: {failed.Reason}");
                Debug.LogWarning($"[AV3 Toggle Bake] '{clip.name}': {result.Skipped} binding(s) weren't written:\n" +
                    string.Join("\n", notes.GetRange(0, System.Math.Min(notes.Count, 50))),
                    avatarRoot != null ? avatarRoot.gameObject : null);
            }

            return result;
        }

        /// <summary>Write one binding's evaluated value onto its resolved target. Returns success.</summary>
        private static bool WriteBinding(AnimationClip clip, ParsedBinding binding)
        {
            var targetObject = binding.WriteTarget as UnityEngine.Object;
            if (targetObject == null)
                return false;

            Undo.RecordObject(targetObject, "Bake Toggle Animation");

            if (binding.IsMaterialSwap)
            {
                var serialized = GetBakeSerialized(targetObject);
                var materials = serialized.FindProperty("m_Materials");
                if (materials == null || !materials.isArray || materials.arraySize == 0)
                    return false;
                var index = Mathf.Clamp(binding.SwapSlot, 0, materials.arraySize - 1);
                materials.GetArrayElementAtIndex(index).objectReferenceValue = binding.ObjectValue;
            }
            else if (binding.Material != null)
            {
                WriteMaterialProperty(clip, binding);
            }
            else if (binding.SerializedProperty != null)
            {
                var serialized = GetBakeSerialized(targetObject);
                var property = serialized.FindProperty(binding.SerializedProperty.propertyPath);
                if (property == null)
                    return false;
                if (!WritePropertyValue(clip, binding, property))
                    return false;
            }
            else
            {
                return false;
            }

            EditorUtility.SetDirty(targetObject);
            return true;
        }

        /// <summary>Write a shader property curve's value onto the material asset via the material
        /// property API. Values are baked onto the material itself (never a property block), so the
        /// change serializes with the asset and affects every user of the material - hence the conflict
        /// check before this point.</summary>
        private static void WriteMaterialProperty(AnimationClip clip, ParsedBinding binding)
        {
            var material = binding.Material;
            var propertyName = GetShaderPropertyName(binding.Binding.propertyName);
            var value = EvaluateCurve(clip, binding.Binding, BakeTime);
            if (material == null || value == null)
                return;

            if (value is Color color)
                material.SetColor(propertyName, color);
            else if (value is Vector3 vector)
                material.SetVector(propertyName, vector);
            else if (value is Vector2 vector2)
                material.SetVector(propertyName, new Vector3(vector2.x, vector2.y, 0f));
            else if (value is Texture texture)
                material.SetTexture(propertyName, texture);
            else if (value is float single)
                material.SetFloat(propertyName, single); // shader ints (_Cull, _Mode...) are floats here

            EditorUtility.SetDirty(material);
        }

        /// <summary>Write an evaluated value onto a component's serialized property, matching the value
        /// type the curve produced to the serialized property type. Returns success.</summary>
        private static bool WritePropertyValue(AnimationClip clip, ParsedBinding binding, SerializedProperty property)
        {
            if (binding.IsObjectReference)
            {
                property.objectReferenceValue = binding.ObjectValue;
                return true;
            }

            var value = EvaluateCurve(clip, binding.Binding, BakeTime);
            if (value == null)
                return false;

            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean:
                    property.boolValue = value is bool flag ? flag : !Mathf.Approximately(System.Convert.ToSingle(value), 0f);
                    return true;
                case SerializedPropertyType.Float:
                    if (value is float single)
                    {
                        property.floatValue = single;
                        return true;
                    }
                    if (value is Vector3 vector)
                    {
                        // a plain float curve aimed at a vector slot is unlikely; only take x
                        property.floatValue = vector.x;
                        return true;
                    }
                    return false;
                case SerializedPropertyType.Integer:
                    if (value is int integer)
                    {
                        property.intValue = integer;
                        return true;
                    }
                    if (value is float singleInt)
                    {
                        property.intValue = Mathf.RoundToInt(singleInt);
                        return true;
                    }
                    return false;
                case SerializedPropertyType.Vector3:
                    if (value is Vector3 third)
                    {
                        property.vector3Value = third;
                        return true;
                    }
                    if (value is Vector2 two)
                    {
                        property.vector3Value = new Vector3(two.x, two.y, 0f);
                        return true;
                    }
                    return false;
                case SerializedPropertyType.Quaternion:
                    if (value is Quaternion rotation)
                    {
                        property.quaternionValue = rotation;
                        return true;
                    }
                    return false;
                case SerializedPropertyType.Color:
                    if (value is Color color)
                    {
                        property.colorValue = color;
                        return true;
                    }
                    return false;
                case SerializedPropertyType.ObjectReference:
                    if (value is UnityEngine.Object referenced)
                    {
                        property.objectReferenceValue = referenced;
                        return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>Resolve the object a binding applies to on the avatar: the animation path is
        /// resolved through <see cref="AV3Helper.FindTransformByAvatarPath"/> (relative to the avatar
        /// root), then the bound component type (if any) is fetched from that transform. The root
        /// binding (empty path) resolves to the avatar root itself.</summary>
        private static UnityEngine.Component ResolveBindingTarget(Transform avatarRoot, EditorCurveBinding binding)
        {
            var transform = AV3Helper.FindTransformByAvatarPath(avatarRoot, binding.path);
            if (transform == null)
                return null;

            if (binding.type != null && typeof(Component).IsAssignableFrom(binding.type))
                return transform.GetComponent(binding.type);

            // no concrete type: the transform itself (also serves m_IsActive-style GameObject bindings)
            return transform;
        }

        /// <summary>Evaluate an object reference curve at the time: the closest key at or before it,
        /// falling back to the first key when the time precedes all of them.</summary>
        private static UnityEngine.Object EvaluateObjectReference(AnimationClip clip, EditorCurveBinding binding, float time)
        {
            var keyframes = AnimationUtility.GetObjectReferenceCurve(clip, binding);
            if (keyframes == null || keyframes.Length == 0)
                return null;

            UnityEngine.Object value = keyframes[0].value;
            foreach (var keyframe in keyframes)
            {
                if (keyframe.time > time)
                    break;
                value = keyframe.value;
            }
            return value;
        }

        // ---------------------------------------------------------------------------------------------
        // Conflict popup
        // ---------------------------------------------------------------------------------------------

        /// <summary>Dispatch an evaluated curve value to the right typed accessor: float, color
        /// (RGBA curves) or vector (xyz curves); null when the binding has no editor curve.</summary>
        private static object EvaluateCurve(AnimationClip clip, EditorCurveBinding binding, float time)
        {
            var curve = AnimationUtility.GetEditorCurve(clip, binding);
            if (curve == null || curve.length <= 0f)
            {
                // object reference curves have no editor curve
                return null;
            }

            // name heuristics run on the plain shader property name so that this package's
            // "material."-prefixed bindings ("material._Color") are detected too
            var shaderProperty = GetShaderPropertyName(binding.propertyName);
            if (IsColorPropertyName(shaderProperty))
                return EvaluateColor(clip, binding, time);
            if (IsVectorPropertyName(shaderProperty))
                return EvaluateVector(clip, binding, time);

            return curve.Evaluate(time);
        }

        private static bool IsColorPropertyName(string name) =>
            name != null && (name.StartsWith("_") && (name.Contains("Color") || name.Contains("Tint")));

        private static bool IsVectorPropertyName(string name) =>
            name != null && name.EndsWith("Vector") || name == "_MainTex_ST" || name == "_BumpMap_ST";

        private static Color EvaluateColor(AnimationClip clip, EditorCurveBinding binding, float time)
        {
            return new Color(
                EvaluateComponent(clip, binding, "r", time, 1f),
                EvaluateComponent(clip, binding, "g", time, 1f),
                EvaluateComponent(clip, binding, "b", time, 1f),
                EvaluateComponent(clip, binding, "a", time, 1f));
        }

        private static Vector3 EvaluateVector(AnimationClip clip, EditorCurveBinding binding, float time)
        {
            return new Vector3(
                EvaluateComponent(clip, binding, "x", time, 0f),
                EvaluateComponent(clip, binding, "y", time, 0f),
                EvaluateComponent(clip, binding, "z", time, 0f));
        }

        private static float EvaluateComponent(AnimationClip clip, EditorCurveBinding binding, string subProperty, float time, float fallback)
        {
            var curve = AnimationUtility.GetEditorCurve(clip, new EditorCurveBinding
            {
                path = binding.path,
                type = binding.type,
                propertyName = binding.propertyName + "." + subProperty,
            });
            if (curve == null || curve.length <= 0f)
                return fallback;
            return curve.Evaluate(time);
        }

        /// <summary>Modal-style popup listing the unsafe materials and unappliable bindings, with
        /// Cancel / Skip These / Override Anyway buttons. Shown centered over the window it comes from.</summary>
        private class AV3ToggleBakerPopup : EditorWindow
        {
            private const int MaxLines = 50;
            private const float WindowWidth = 520f;

            private string _clipName;
            private Analysis _analysis;
            private Action<BakeDecision> _onDecide;
            private Vector2 _scroll;

            public static void Show(string clipName, Analysis analysis, Action<BakeDecision> onDecide)
            {
                // grab the anchor window BEFORE anything else: showing the popup (or creating
                // the window at all) steals focus, which would make focusedWindow this popup
                var owner = EditorWindow.focusedWindow;
                // also before setting minSize: Unity resets the window position to (0, 0)
                // when minSize is assigned, so any earlier positioning would be discarded
                var anchor = owner != null ? (Rect)owner.position : new Rect(0f, 0f, Screen.width, Screen.height);

                var window = CreateInstance<AV3ToggleBakerPopup>();
                window.titleContent = new GUIContent("AV3 Toggle Bake");
                window._clipName = clipName;
                window._analysis = analysis;
                window._onDecide = onDecide;
                window.minSize = new Vector2(WindowWidth, 200f);

                var height = Mathf.Clamp(analysis == null ? 240f
                    : 120f + (analysis.UntrackedBindings.Count + analysis.UnsafeMaterials.Count + analysis.FailedBindings.Count) * 16f,
                    240f, Mathf.Max(240f, Screen.height - 120f));
                window.ShowPopup();

                // center the popup over the anchor window (after ShowPopup, so the popup can't
                // reposition/resize itself afterwards - Unity resets the rect on minSize changes)
                window.position = new Rect(
                    Mathf.Max(0f, Mathf.Min(anchor.x + (anchor.width - WindowWidth) * 0.5f, Screen.width - WindowWidth)),
                    Mathf.Max(0f, Mathf.Min(anchor.y + (anchor.height - height) * 0.5f, Screen.height - height)),
                    WindowWidth,
                    height);
            }

            private void OnGUI()
            {
                if (_analysis == null)
                {
                    Close();
                    return;
                }

                _scroll = EditorGUILayout.BeginScrollView(_scroll);

                EditorGUILayout.LabelField("Baking", EditorStyles.boldLabel);
                EditorGUILayout.LabelField($"Clip '{_clipName}': the values below will be applied to the avatar.");

                if (_analysis.UntrackedBindings.Count > 0)
                {
                    EditorGUILayout.Space(4);
                    EditorGUILayout.LabelField("These edits aren't in a git repo:", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("Without a repo they can't be reverted through git (only session Undo).", EditorStyles.miniLabel);
                    for (int i = 0; i < Mathf.Min(_analysis.UntrackedBindings.Count, MaxLines); i++)
                    {
                        var untracked = _analysis.UntrackedBindings[i];
                        EditorGUILayout.LabelField($"{untracked.Description}: {untracked.Reason}", EditorStyles.wordWrappedMiniLabel);
                    }
                    if (_analysis.UntrackedBindings.Count > MaxLines)
                        EditorGUILayout.LabelField($"...and {_analysis.UntrackedBindings.Count - MaxLines} more");
                }

                if (_analysis.UnsafeMaterials.Count > 0)
                {
                    EditorGUILayout.Space(4);
                    EditorGUILayout.LabelField($"These materials are shared or swapped ({_analysis.UnsafeMaterials.Count}):", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("Writing a baked value would affect every renderer using them.", EditorStyles.miniLabel);
                    for (int i = 0; i < Mathf.Min(_analysis.UnsafeMaterials.Count, MaxLines); i++)
                    {
                        var conflict = _analysis.UnsafeMaterials[i];
                        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                        EditorGUILayout.LabelField(conflict.Material != null ? conflict.Material.name : "(null)", EditorStyles.boldLabel);
                        EditorGUILayout.SelectableLabel(string.Join(", ", conflict.Properties), EditorStyles.wordWrappedMiniLabel);
                        EditorGUILayout.LabelField(string.Join("; ", conflict.Reasons), EditorStyles.wordWrappedMiniLabel);
                        EditorGUILayout.EndVertical();
                    }
                    if (_analysis.UnsafeMaterials.Count > MaxLines)
                        EditorGUILayout.LabelField($"...and {_analysis.UnsafeMaterials.Count - MaxLines} more");
                }

                if (_analysis.FailedBindings.Count > 0)
                {
                    EditorGUILayout.Space(4);
                    EditorGUILayout.LabelField($"These bindings can't be applied ({_analysis.FailedBindings.Count}):", EditorStyles.boldLabel);
                    for (int i = 0; i < Mathf.Min(_analysis.FailedBindings.Count, MaxLines); i++)
                    {
                        var failed = _analysis.FailedBindings[i];
                        EditorGUILayout.LabelField($"{failed.Description}: {failed.Reason}", EditorStyles.wordWrappedMiniLabel);
                    }
                    if (_analysis.FailedBindings.Count > MaxLines)
                        EditorGUILayout.LabelField($"...and {_analysis.FailedBindings.Count - MaxLines} more");
                }

                EditorGUILayout.EndScrollView();
                EditorGUILayout.Space(6);

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Cancel", GUILayout.Height(24f)))
                        Decide(BakeDecision.Cancel);
                    if (GUILayout.Button("Skip These", GUILayout.Height(24f)))
                        Decide(BakeDecision.SkipConflicts);
                    if (GUILayout.Button("Override Anyway", GUILayout.Height(24f)))
                        Decide(BakeDecision.OverrideAnyway);
                }
            }

            private void Decide(BakeDecision decision)
            {
                var callback = _onDecide;
                _onDecide = null;
                Close();
                callback?.Invoke(decision);
            }
        }
    }
}
#endif
