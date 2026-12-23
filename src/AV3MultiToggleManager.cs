#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using d4rkpl4y3r.AV3ToggleUtil.Util;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

using static d4rkpl4y3r.AV3ToggleUtil.Util.AV3Helper;

namespace d4rkpl4y3r.AV3ToggleUtil
{
    /// <summary>
    /// Inspect "multi toggles" inside the FX animator controller (the last base animation layer) of the
    /// currently selected avatar. Detection &amp; display only. There are two equivalent forms:
    ///
    /// 1. A state machine where:
    ///  - every state is targeted by exactly one any-state transition with a single condition of an
    ///    int parameter == value (all the same parameter, different values per state; other
    ///    any-state transitions like exits are ignored),
    ///  - no state has any transitions going out of it,
    ///  - every state's motion is a single AnimationClip (no blend trees) whose float/int curves are
    ///    all effectively constant (multiple keys allowed only if they all hold the same value).
    ///
    /// 2. A 1d blend tree (Simple1D, automatic thresholds off, not normalized) that is directly the
    ///    motion of a state, whose children are all clips (no nested trees) placed at strictly
    ///    increasing integer thresholds, with every child clip's curves effectively constant.
    /// </summary>
    public class MultiToggleManager : EditorWindow
    {
        private Vector2 scrollPos;
        private int selectedToggleIndex = -1;

        private VRCAvatarDescriptor lastFoundAvatarDescriptor;

        /// <summary>
        /// One column of the table: a toggle entry. For state machines it's one of the machine's states
        /// (the state name is the column name); for blend trees it's a child clip of the tree at a given threshold.
        /// </summary>
        private readonly struct MultiToggleStateEntry
        {
            public readonly string name;
            public readonly AnimationClip clip;
            public readonly int toggleId;

            public MultiToggleStateEntry(string name, AnimationClip clip, int toggleId)
            {
                this.name = name;
                this.clip = clip;
                this.toggleId = toggleId;
            }
        }

        /// <summary>One row of the table: a single binding (path + property) of the states' clips.</summary>
        private class BindingRow
        {
            public string path;
            public System.Type bindType;
            public string propertyName;
            public bool isObjectReference;
            public bool isMaterialSwap; // material slot swap on a renderer -> editable material field
            public bool isBool; // boolean-ish binding (see AV3Helper.IsBoolBinding) -> rendered as a checkbox
            public readonly Dictionary<int, BindingCell> perState = new Dictionary<int, BindingCell>(); // state instance id -> cell
        }

        private struct BindingCell
        {
            public bool hasValue;
            public string display;
            public bool boolValue;
            public UnityEngine.Object reference;
            public bool isPPtr; // texture/reference curve (isPPtrCurve): can't be read off the live avatar scene value
        }

        /// <summary>Header label color for a state whose every value already matches the live scene.
        /// Light desaturated green.</summary>
        private static readonly Color SceneMatchHeaderColor = new Color(0.66f, 0.90f, 0.66f);

        private enum ToggleKind
        {
            StateMachine,
            BlendTree,
        }

        private class MultiToggleInfo
        {
            public ToggleKind kind;
            public AnimatorStateMachine stateMachine;
            public BlendTree tree;
            public string treeStateName; // the first state whose motion is this tree (blend tree entries only)
            public string toggleParameter;
            public readonly List<MultiToggleStateEntry> states = new List<MultiToggleStateEntry>();
            public readonly List<BindingRow> rows = new List<BindingRow>();
        }

        /// <summary>
        /// Analyze a state machine against the multi toggle contract (see class docs).
        /// Returns a <see cref="MultiToggleInfo"/> with the states sorted by their toggle value and the
        /// union of their clip's bindings as rows, or null if it is not a multi toggle state machine.
        /// The owning controller is used to resolve the declared int parameters.
        /// </summary>
        private static MultiToggleInfo AnalyzeMultiToggleStateMachine(AnimatorController controller, AnimatorStateMachine stateMachine)
        {
            if (stateMachine == null)
                return null;

            var parameters = controller?.parameters ?? Array.Empty<AnimatorControllerParameter>();
            var intParameters = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].type == AnimatorControllerParameterType.Int && !string.IsNullOrEmpty(parameters[i].name))
                    intParameters.Add(parameters[i].name);
            }

            var children = stateMachine.states ?? Array.Empty<ChildAnimatorState>();
            var states = new List<AnimatorState>(children.Length);
            var stateIds = new HashSet<int>(children.Length);
            for (int i = 0; i < children.Length; i++)
            {
                if (children[i].state != null)
                {
                    states.Add(children[i].state);
                    stateIds.Add(children[i].state.GetInstanceID());
                }
            }

            if (states.Count == 0)
                return null;

            // states must not transition anywhere on their own (they're purely driven by the toggle)
            for (int i = 0; i < states.Count; i++)
            {
                var outgoing = states[i].transitions ?? Array.Empty<AnimatorStateTransition>();
                if (outgoing.Length > 0)
                    return null;
            }

            var targetInfo = new Dictionary<int, (int toggleId, string parameter)>();
            var anyTransitions = stateMachine.anyStateTransitions ?? Array.Empty<AnimatorStateTransition>();
            for (int i = 0; i < anyTransitions.Length; i++)
            {
                var transition = anyTransitions[i];
                if (transition == null || transition.destinationState == null)
                    continue;

                var destId = transition.destinationState.GetInstanceID();
                if (!stateIds.Contains(destId))
                    continue;

                var conditions = transition.conditions;
                if (conditions == null || conditions.Length != 1)
                    return null;

                var cond = conditions[0];
                if (cond.mode != AnimatorConditionMode.Equals
                    || string.IsNullOrEmpty(cond.parameter)
                    || !intParameters.Contains(cond.parameter))
                    return null;

                if (targetInfo.TryGetValue(destId, out var existing))
                {
                    if (!string.Equals(existing.parameter, cond.parameter, StringComparison.Ordinal))
                        return null;
                    continue;
                }

                targetInfo[destId] = (Mathf.RoundToInt(cond.threshold), cond.parameter);
            }

            // every state targeted exactly once, on the same int parameter with different values
            if (targetInfo.Count != states.Count)
                return null;

            string toggleParameter = null;
            var usedIds = new HashSet<int>();
            foreach (var entry in targetInfo)
            {
                if (toggleParameter == null)
                    toggleParameter = entry.Value.parameter;
                else if (!string.Equals(toggleParameter, entry.Value.parameter, StringComparison.Ordinal))
                    return null;
                if (!usedIds.Add(entry.Value.toggleId))
                    return null;
            }

            var info = new MultiToggleInfo
            {
                kind = ToggleKind.StateMachine,
                stateMachine = stateMachine,
                toggleParameter = toggleParameter,
            };
            var rowIndexOf = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                if (!(state.motion is AnimationClip clip))
                    return null;

                if (!IsEffectivelyConstant(clip))
                    return null;

                info.states.Add(new MultiToggleStateEntry(state.name, clip, targetInfo[state.GetInstanceID()].toggleId));
                CollectStateBindings(clip, clip.GetInstanceID(), info.rows, rowIndexOf);
            }

            info.states.Sort(CompareStateEntries);
            info.rows.Sort(CompareBindingRows);
            return info;
        }

        private static int CompareStateEntries(MultiToggleStateEntry a, MultiToggleStateEntry b)
        {
            if (a.toggleId != b.toggleId)
                return a.toggleId.CompareTo(b.toggleId);
            return string.Compare(a.name, b.name, StringComparison.Ordinal);
        }

        /// <summary>
        /// Analyze a 1d blend tree as a multi toggle: the tree switches between its child clips based on the
        /// value of its blend parameter. Qualifies when it's a Simple1D tree with automatic thresholds off,
        /// not using normalized values, 2+ child clips (no nested trees), strictly increasing integer thresholds,
        /// and every child clip is effectively constant.
        /// </summary>
        private static MultiToggleInfo AnalyzeMultiToggleBlendTree(BlendTree tree, string stateName)
        {
            if (tree == null)
                return null;

            if (tree.blendType != BlendTreeType.Simple1D)
                return null;
            if (tree.useAutomaticThresholds)
                return null;
            if (IsNormalizedBlendTree(tree))
                return null;

            var children = tree.children ?? Array.Empty<ChildMotion>();
            if (children.Length < 2)
                return null;

            float previousThreshold = float.NegativeInfinity;
            var seenThresholds = new HashSet<float>();
            for (int i = 0; i < children.Length; i++)
            {
                var child = children[i];
                if (!(child.motion is AnimationClip clip))
                    return null;

                if (float.IsNaN(child.threshold) || float.IsInfinity(child.threshold))
                    return null;

                if (child.threshold != Mathf.RoundToInt(child.threshold))
                    return null;
                if (child.threshold <= previousThreshold)
                    return null;
                if (!seenThresholds.Add(child.threshold))
                    return null;
                previousThreshold = child.threshold;
            }

            var info = new MultiToggleInfo
            {
                kind = ToggleKind.BlendTree,
                tree = tree,
                treeStateName = stateName,
                toggleParameter = string.IsNullOrEmpty(tree.blendParameter) ? "?" : tree.blendParameter,
            };
            var rowIndexOf = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < children.Length; i++)
            {
                var child = children[i];
                var clip = (AnimationClip)child.motion;
                if (!IsEffectivelyConstant(clip))
                    return null;

                info.states.Add(new MultiToggleStateEntry(clip.name, clip, Mathf.RoundToInt(child.threshold)));
                CollectStateBindings(clip, clip.GetInstanceID(), info.rows, rowIndexOf);
            }

            info.states.Sort(CompareStateEntries);
            info.rows.Sort(CompareBindingRows);
            return info;
        }

        /// <summary>
        /// Whether the tree blends using normalized values (min/max remapped to 0..1) instead of the
        /// literal parameter values. No public API exposes this in 2022.3, so it's read from the
        /// serialized data.
        /// </summary>
        private static bool IsNormalizedBlendTree(BlendTree tree)
        {
            var serializedObject = new SerializedObject(tree);
            var property = serializedObject.FindProperty("m_NormalizedBlendValues");
            return property != null && property.boolValue;
        }

        private static int CompareBindingRows(BindingRow a, BindingRow b)
        {
            int c = string.Compare(a.path, b.path, StringComparison.Ordinal);
            if (c != 0)
                return c;
            if (a.isObjectReference != b.isObjectReference)
                return a.isObjectReference ? 1 : -1;
            return string.Compare(a.propertyName, b.propertyName, StringComparison.Ordinal);
        }

        /// <summary>True when every float/int curve of the clip holds one single value across all of its keys.</summary>
        private static bool IsEffectivelyConstant(AnimationClip clip)
        {
            var bindings = AnimationUtility.GetCurveBindings(clip);
            for (int i = 0; i < bindings.Length; i++)
            {
                var binding = bindings[i];
                if (binding.isPPtrCurve)
                    continue;

                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (curve == null)
                    continue;

                var keys = curve.keys;
                for (int k = 1; k < keys.Length; k++)
                {
                    if (keys[k].value != keys[0].value)
                        return false;
                }
            }

            return true;
        }

        /// <summary>The curve's value for a state at a constant time (the clips are verified to have
        /// effectively constant curves, but any curve can have changed since): clamps into the curve's
        /// key range so a curve edited away from t=0 still yields its edge value.</summary>
        private static float GetCellCurveValue(AnimationClip clip, EditorCurveBinding binding)
        {
            var curve = AnimationUtility.GetEditorCurve(clip, binding);
            if (curve == null || curve.length <= 0f)
                return 0f;
            return curve.Evaluate(Mathf.Clamp(0f, curve.keys[0].time, curve.keys[curve.length - 1].time));
        }

        /// <summary>Add the clip's curve &amp; object reference bindings to the row set, filling this state's cell for each row.</summary>
        private static void CollectStateBindings(AnimationClip clip, int stateId, List<BindingRow> rows, Dictionary<string, int> rowIndexOf)
        {
            var bindings = AnimationUtility.GetCurveBindings(clip);
            for (int i = 0; i < bindings.Length; i++)
            {
                var binding = bindings[i];
                var isPPtr = binding.isPPtrCurve;

                var key = $"{binding.path}|{binding.propertyName}|{binding.type.FullName}";
                if (!rowIndexOf.TryGetValue(key, out var rowIndex))
                {
                    rowIndex = rows.Count;
                    rowIndexOf[key] = rowIndex;
                    rows.Add(new BindingRow
                    {
                        path = binding.path,
                        bindType = binding.type,
                        propertyName = binding.propertyName,
                        isBool = IsBoolBinding(binding),
                    });
                }

                if (!isPPtr)
                {
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    if (curve != null && curve.keys.Length > 0)
                    {
                        float value = GetCellCurveValue(clip, binding);
                        rows[rowIndex].perState[stateId] = new BindingCell
                        {
                            hasValue = true,
                            boolValue = value != 0f,
                            display = rows[rowIndex].isBool ? null : FormatValue(value),
                        };
                        continue;
                    }

                    rows[rowIndex].perState[stateId] = default;
                }
                else
                {
                    rows[rowIndex].perState[stateId] = new BindingCell { hasValue = false, isPPtr = true };
                }
            }

            var objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            for (int i = 0; i < objectBindings.Length; i++)
            {
                var binding = objectBindings[i];
                var isMaterialSwap = IsMaterialSwapBinding(binding);
                var key = $"OBJ:{binding.path}|{binding.propertyName}|{binding.type.FullName}";
                if (!rowIndexOf.TryGetValue(key, out var rowIndex))
                {
                    rowIndex = rows.Count;
                    rowIndexOf[key] = rowIndex;
                    rows.Add(new BindingRow
                    {
                        path = binding.path,
                        bindType = binding.type,
                        propertyName = binding.propertyName,
                        isObjectReference = true,
                        isMaterialSwap = isMaterialSwap,
                    });
                }

                var keyframes = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                rows[rowIndex].perState[stateId] = new BindingCell
                {
                    hasValue = keyframes != null && keyframes.Length > 0,
                    reference = keyframes != null && keyframes.Length > 0 ? keyframes[keyframes.Length - 1].value : null,
                };
            }
        }

        /// <summary>
        /// Scan the whole controller (layers and nested sub state machines, recursively) and return the
        /// path + analysis of every multi toggle found: qualifying state machines and 1d blend trees that
        /// are directly the motion of a state (deduplicated by tree instance).
        /// </summary>
        private static List<(string path, MultiToggleInfo info)> FindMultiToggles(AnimatorController controller)
        {
            var results = new List<(string path, MultiToggleInfo info)>();
            if (controller == null)
                return results;

            var seenTrees = new HashSet<int>();

            void Scan(AnimatorStateMachine stateMachine, string path)
            {
                if (stateMachine == null)
                    return;

                var info = AnalyzeMultiToggleStateMachine(controller, stateMachine);
                if (info != null)
                    results.Add((path, info));

                var stateChildren = stateMachine.states ?? Array.Empty<ChildAnimatorState>();
                for (int i = 0; i < stateChildren.Length; i++)
                {
                    var state = stateChildren[i].state;
                    if (state == null)
                        continue;

                    var tree = state.motion as BlendTree;
                    if (tree == null)
                    continue;

                if (!seenTrees.Add(tree.GetInstanceID()))
                    continue; // dedupe trees shared by multiple states

                    var treeInfo = AnalyzeMultiToggleBlendTree(tree, state.name);
                    if (treeInfo != null)
                        results.Add((string.IsNullOrEmpty(path) ? state.name : $"{path}/{state.name}", treeInfo));
                }

                var childBindings = stateMachine.stateMachines ?? Array.Empty<ChildAnimatorStateMachine>();
                for (int i = 0; i < childBindings.Length; i++)
                {
                    var child = childBindings[i].stateMachine;
                    if (child == null)
                        continue;
                    Scan(child, string.IsNullOrEmpty(path) ? child.name : $"{path}/{child.name}");
                }
            }

            var layers = controller.layers ?? Array.Empty<AnimatorControllerLayer>();
            for (int i = 0; i < layers.Length; i++)
            {
                Scan(layers[i].stateMachine, layers[i].name);
            }

            return results;
        }

        private const float ColumnWidthMin = 90f;
        private const float ColumnWidthMax = 130f;
        private const float ColumnTextPadding = 6f;
        private const float PathColumnWidthMin = 200f;
        private const float PathColumnWidthMax = 300f;
        private const float PropColumnWidthMin = 100f;
        private const float PropColumnWidthMax = 220f;
        private const float RowPadding = 1f;
        private const float ColumnPadding = 4f;
        private static readonly float RowHeight = EditorGUIUtility.singleLineHeight + 2f;

        /// <summary>Compute the width of each state column based on the length of its (possibly shortened) header, clamped to &lt;see cref="ColumnWidthMin"/&gt;/&lt;see cref="ColumnWidthMax"/&gt;.</summary>
        private static List<float> BuildColumnWidths(List<MultiToggleStateEntry> states)
        {
            var widths = new List<float>(states.Count);
            foreach (var entry in states)
            {
                var size = GUI.skin.label.CalcSize(new GUIContent($"{GetShortStateName(states, entry.name)} ({entry.toggleId})"));
                widths.Add(Mathf.Clamp(size.x + ColumnTextPadding, ColumnWidthMin, ColumnWidthMax));
            }
            return widths;
        }

        /// <summary>
        /// The state name with the longest common whole-word prefix of all the states' names removed.
        /// The strip point must be a position where every name starts a new word - words start after a
        /// space, at a camel-case word start (an uppercase letter right after a lowercase letter or
        /// digit, e.g. "Fluid|Off"), or at the very beginning. Positions are checked from the end of the
        /// shared prefix down, so the stripped part always contains only complete words.
        /// </summary>
        private static string GetShortStateName(List<MultiToggleStateEntry> states, string name)
        {
            // find the longest common prefix of all the names
            int commonLength = name.Length;
            for (int i = 1; i < states.Count; i++)
            {
                var other = states[i].name;
                int n = Mathf.Min(commonLength, other.Length);
                int j = 0;
                while (j < n && name[j] == other[j])
                    j++;
                commonLength = j;
                if (commonLength == 0)
                    break;
            }

            // the strip point is the farthest position where every name starts a new word - this can
            // sit inside the shared prefix ("Hat| OFF") or exactly at its end ("ToggleFluid|Off")
            for (int p = commonLength; p > 0; p--)
            {
                bool allStartWords = true;
                for (int i = 0; i < states.Count; i++)
                {
                    var other = states[i].name;
                    // also guards against stripping a name down to an empty header
                    if (other.Length <= p || !IsWordStartInName(other, p))
                    {
                        allStartWords = false;
                        break;
                    }
                }
                if (allStartWords)
                    return name.Substring(p);
            }

            return name;
        }

        /// <summary>
        /// Whether a word starts at the given index in the name: after a space, at a camel-case
        /// word start (uppercase right after a lowercase letter or digit), or at the beginning.
        /// </summary>
        private static bool IsWordStartInName(string name, int index)
        {
            if (index == 0)
                return true;
            var previous = name[index - 1];
            var current = name[index];
            if (previous == ' ')
                return current != ' '; // never leave a leading space
            return char.IsUpper(current) && (char.IsLower(previous) || char.IsDigit(previous));
        }

        /// <summary>Compute the widths of the leading path &amp; property columns based on the width of their widest content.</summary>
        private static (float pathWidth, float propertyWidth) BuildBindingColumnWidths(Transform avatarRoot, List<BindingRow> rows)
        {
            float pathWidth = PathColumnWidthMin;
            float propertyWidth = PropColumnWidthMin;
            foreach (var row in rows)
            {
                var pathSize = GUI.skin.label.CalcSize(GetPathContent(row.path));
                pathWidth = Mathf.Max(pathWidth, Mathf.Clamp(pathSize.x + ColumnTextPadding, PathColumnWidthMin, PathColumnWidthMax));

                var propertyLabel = GetPropertyLabel(avatarRoot, row) ?? row.propertyName;
                var propertySize = GUI.skin.label.CalcSize(new GUIContent(propertyLabel));
                propertyWidth = Mathf.Max(propertyWidth, Mathf.Clamp(propertySize.x + ColumnTextPadding, PropColumnWidthMin, PropColumnWidthMax));
            }
            return (pathWidth, propertyWidth);
        }

        /// <summary>Display an empty (root) path as '(root)' so the column stays readable.</summary>
        private static GUIContent GetPathContent(string path)
        {
            return new GUIContent(path.Length > 0 ? path : "(root)");
        }

        /// <summary>
        /// The label shown in the property cell for a constraint source-slot row: the transform's own name
        /// (safe even if it contains slashes) + the sub-property (e.g. "Head" for Sources.source2.Head where
        /// the transform is named "Head"). Null when the row is not a resolvable constraint source slot.
        /// </summary>
        private static string GetPropertyLabel(Transform avatarRoot, BindingRow row)
        {
            if (ResolveBindingTarget(avatarRoot, row) is not VRC.Dynamics.VRCConstraintBase constraint)
                return null;
            if (!TryGetConstraintSourceSlot(row.bindType, row.propertyName, out var sourceSlot))
                return null;
            var sourceTransform = GetConstraintSourceTransform(constraint, sourceSlot);
            if (sourceTransform == null || GetTransformPath(avatarRoot, sourceTransform) == null)
                return null;
            // everything after "Sources.source<i>" (the sub-property, e.g. "Weight")
            var subStart = row.propertyName.IndexOf('.', "Sources.source".Length);
            var subProperty = subStart >= 0 ? row.propertyName[(subStart + 1)..] : string.Empty;
            return subProperty.Length > 0 ? $"{sourceTransform.name}.{subProperty}" : sourceTransform.name;
        }

        /// <summary>
        /// The full avatar path to show in the tooltip of a constraint source-slot row, with the matching
        /// replacement label (same rules as the property cell). Null when the row is not such a slot.
        /// </summary>
        private static string TryGetConstraintSourceTooltip(Transform avatarRoot, BindingRow row, out string label, out Transform sourceTransform)
        {
            string path = null;
            sourceTransform = null;
            if (ResolveBindingTarget(avatarRoot, row) is VRC.Dynamics.VRCConstraintBase constraint &&
                TryGetConstraintSourceSlot(row.bindType, row.propertyName, out var sourceSlot))
            {
                sourceTransform = GetConstraintSourceTransform(constraint, sourceSlot);
                path = sourceTransform == null ? null : GetTransformPath(avatarRoot, sourceTransform);
            }
            label = path != null ? GetPropertyLabel(avatarRoot, row) : null;
            return path;
        }

        /// <summary>
        /// Resolve the object a binding's path &amp; type point at: Transform / GameObject bindings are the
        /// transform itself, component bindings are that component on the transform. Null when the path or
        /// the component on it can't be found.
        /// </summary>
        private static UnityEngine.Object ResolveBindingTarget(Transform avatarRoot, BindingRow row)
        {
            if (avatarRoot == null || row.bindType == null)
                return null;

            var transform = FindTransformByAvatarPath(avatarRoot, row.path);
            if (transform == null)
                return null;

            if (row.bindType == typeof(Transform) || row.bindType == typeof(GameObject))
                return transform;

            if (typeof(Component).IsAssignableFrom(row.bindType))
                return transform.GetComponent(row.bindType);

            return null; // not a component-typed binding (rare) -> fall back to the path text
        }

        /// <summary>Whether every binding of a state's clip currently holds the same value the live
        /// avatar scene has for it (same read as the toggle menu: AnimationUtility.GetFloatValue for
        /// curves, the renderer's current material for swaps). Rows without a value in this state (no
        /// curve) or rows that can't be scene-read (PPtr references) are ignored.
        /// When differences is non-null, each row whose clip value differs from the scene (or whose
        /// scene value can't be read) is listed for the header tooltip.</summary>
        private static bool StateMatchesScene(MultiToggleInfo info, MultiToggleStateEntry entry, Transform avatarRoot, bool sceneValuesReadable, StringBuilder differences = null)
        {
            if (avatarRoot == null)
                return false;

            var bindings = AnimationUtility.GetCurveBindings(entry.clip);
            var objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(entry.clip);
            var allMatch = true;
            var unreadableRows = 0;

            foreach (var row in info.rows)
            {
                row.perState.TryGetValue(entry.clip.GetInstanceID(), out var cell);
                if (!cell.hasValue)
                    continue; // no value in this state -> nothing to compare

                if (row.isObjectReference || cell.isPPtr)
                {
                    // object references aren't scene-readable; they neither match nor block anything
                    continue;
                }

                if (row.isMaterialSwap)
                {
                    var keyframes = AnimationUtility.GetObjectReferenceCurve(entry.clip, FindBinding(objectBindings, row));
                    var clipMaterial = keyframes == null || keyframes.Length == 0 ? cell.reference : keyframes[keyframes.Length - 1].value;
                    var current = GetCurrentMaterialAt(avatarRoot, row);
                    if (current != clipMaterial)
                    {
                        allMatch = false;
                        differences?.AppendLine($"{row.path} | {row.propertyName}: clip={(clipMaterial != null ? clipMaterial.name : "null")} scene={(current != null ? current.name : "null/unreadable")}");
                    }
                    continue;
                }

                var binding = FindBinding(bindings, row);
                if (binding.path == null)
                    continue;

                if (!TryGetSceneFloatValue(avatarRoot, binding, out var sceneValue))
                {
                    allMatch = false;
                    unreadableRows++;
                    differences?.AppendLine($"{row.path} | {row.propertyName}: scene value unreadable");
                    continue;
                }

                if (!Mathf.Approximately(GetCellCurveValue(entry.clip, binding), sceneValue))
                {
                    allMatch = false;
                    differences?.AppendLine($"{row.path} | {row.propertyName}: clip={FormatValue(GetCellCurveValue(entry.clip, binding))} scene={FormatValue(sceneValue)}");
                }
            }

            // "Copy From Avatar" only makes sense when every curve value can be read from the scene
            sceneValuesReadable = unreadableRows == 0;
            return allMatch;
        }

        /// <summary>Find the clip binding that matches a row's path, property &amp; type. Default has a
        /// null path when nothing matched.</summary>
        private static EditorCurveBinding FindBinding(EditorCurveBinding[] bindings, BindingRow row)
        {
            foreach (var binding in bindings)
            {
                if (binding.path == row.path && binding.propertyName == row.propertyName && binding.type == row.bindType)
                    return binding;
            }
            return default;
        }

        // scene value read helpers -------------------------------------------------------------------

        private const string MaterialPropertyPrefix = "material.";

        /// <summary>The property name minus its last segment ("material._Color.x" -> "material._Color",
        /// "m_LocalPosition.y" -> "m_LocalPosition"); null when the name has no dot.</summary>
        private static string GetParentPropertyName(string propertyName)
        {
            int dotIndex = propertyName.LastIndexOf('.');
            return dotIndex > 0 ? propertyName.Substring(0, dotIndex) : null;
        }

        /// <summary>Read the live scene's float value for a curve binding, falling back from the direct
        /// scalar read (AnimationUtility.GetFloatValue) to blendshape weights, serialized properties,
        /// then "material."-routed shader properties.</summary>
        private static bool TryGetSceneFloatValue(Transform avatarRoot, EditorCurveBinding binding, out float value)
        {
            var target = ResolveBindingTargetFromBinding(avatarRoot, binding);
            var gameObject = (target as Component)?.gameObject ?? (target as GameObject);
            if (gameObject == null)
            {
                value = 0f;
                return false;
            }

            if (AnimationUtility.GetFloatValue(gameObject, binding, out value))
                return true;

            if (TryGetBlendShapeValue(gameObject, binding, out value))
                return true;

            if (TryGetSerializedPropertyValue(avatarRoot, binding, out value))
                return true;

            var propertyName = binding.propertyName;

            // "material."-prefixed bindings first: the prefix contains a dot, so the parent-name branch
            // would mistreat "material" as the parent. Strip it, then split off a single-letter channel
            // suffix if present ("material._Color.r" -> property "_Color", channel "r").
            if (propertyName.StartsWith(MaterialPropertyPrefix) && propertyName.Length > MaterialPropertyPrefix.Length)
            {
                var shaderProperty = propertyName.Substring(MaterialPropertyPrefix.Length);
                string channelSuffix = null;
                int dotIndex = shaderProperty.LastIndexOf('.');
                if (dotIndex > 0 && shaderProperty.Length - dotIndex - 1 == 1)
                {
                    channelSuffix = shaderProperty.Substring(dotIndex + 1);
                    shaderProperty = shaderProperty.Substring(0, dotIndex);
                }
                return TryGetMaterialShaderPropertyValue(avatarRoot, binding.path, channelSuffix, shaderProperty, out value);
            }

            var parentName = GetParentPropertyName(propertyName);
            if (parentName != null)
            {
                if (TryGetMaterialShaderPropertyValue(avatarRoot, binding.path, GetChannelSuffix(propertyName), parentName, out value))
                    return true;

                // plain serialized field (m_LocalPosition.x -> m_LocalPosition)
                var parentBinding = new EditorCurveBinding
                {
                    path = binding.path,
                    type = binding.type,
                    propertyName = parentName,
                };
                return TryGetSerializedPropertyValue(avatarRoot, parentBinding, out value);
            }

            return TryGetSerializedPropertyValue(avatarRoot, binding, out value);
        }

        /// <summary>The single-letter channel suffix after the last dot ("m_LocalPosition.x" -> "x"),
        /// null when the last segment isn't a single letter or there's no dot.</summary>
        private static string GetChannelSuffix(string propertyName)
        {
            int dotIndex = propertyName.LastIndexOf('.');
            return dotIndex >= 0 && propertyName.Length - dotIndex - 1 == 1 ? propertyName.Substring(dotIndex + 1) : null;
        }

        /// <summary>Read a blendshape's current weight for a "blendShape.NAME"-shaped binding, searching
        /// every SkinnedMeshRenderer on the target GameObject (the binding's type may be the renderer,
        /// its GameObject, or the Transform). False for other names or when no renderer has the shape.</summary>
        private static bool TryGetBlendShapeValue(GameObject gameObject, EditorCurveBinding binding, out float value)
        {
            value = 0f;
            if (gameObject == null)
                return false;

            const string prefix = "blendShape.";
            var shapeName = binding.propertyName;
            if (!shapeName.StartsWith(prefix) || shapeName.Length == prefix.Length)
                return false;
            shapeName = shapeName.Substring(prefix.Length);

            var renderers = gameObject.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            foreach (var renderer in renderers)
            {
                var mesh = renderer.sharedMesh;
                var shapeIndex = mesh != null ? mesh.GetBlendShapeIndex(shapeName) : -1;
                if (shapeIndex < 0)
                    continue;

                value = renderer.GetBlendShapeWeight(shapeIndex);
                return true;
            }
            return false;
        }

        /// <summary>Read a shader property's current float value from the materials of the renderer at
        /// the binding's path. `propertySuffix` is the plain shader property name ("_Color"); the
        /// binding suffix ("r", "x", or null for whole-property/color/float curves) decides which
        /// channel of Color/Vector values is compared, and whether a plain float is readable at all.</summary>
        private static bool TryGetMaterialShaderPropertyValue(Transform avatarRoot, string path, string propertySuffix, string propertyName, out float value)
        {
            value = 0f;
            if (ResolveBindingTarget(avatarRoot, new BindingRow { path = path, bindType = typeof(Renderer) }) is not Renderer renderer)
                return false;

            var materials = renderer.sharedMaterials; // cached: the property returns a copy per access
            foreach (var material in materials)
            {
                if (material == null || !material.HasProperty(propertyName))
                    continue;

                if (string.IsNullOrEmpty(propertySuffix))
                {
                    // whole-property curve: only float properties have a readable scalar here -
                    // color/vector curves always carry per-channel suffixes, so a root-level curve
                    // without a suffix only ever binds a plain float property.
                    value = material.GetFloat(propertyName);
                    return true;
                }

                switch (propertySuffix)
                {
                    case "r":
                        value = material.GetColor(propertyName).r;
                        return true;
                    case "g":
                        value = material.GetColor(propertyName).g;
                        return true;
                    case "b":
                        value = material.GetColor(propertyName).b;
                        return true;
                    case "a":
                        value = material.GetColor(propertyName).a;
                        return true;
                    case "x":
                        value = material.GetVector(propertyName).x;
                        return true;
                    case "y":
                        value = material.GetVector(propertyName).y;
                        return true;
                    case "z":
                        value = material.GetVector(propertyName).z;
                        return true;
                    case "w":
                        value = material.GetVector(propertyName).w;
                        return true;
                }
            }
            return false; // no material on the renderer has the property
        }

        /// <summary>Read a serialized scalar field for a curve binding on the avatar. Handles GameObject-typed
        /// bindings (activeSelf), material slots (m_Materials.Array.data[N]) and plain component properties.</summary>
        private static bool TryGetSerializedPropertyValue(Transform avatarRoot, EditorCurveBinding binding, out float value)
        {
            value = 0f;

            // GameObject-typed bindings (m_IsActive) bind to the GameObject itself - FindProperty can't see it there
            if (binding.type == typeof(GameObject))
            {
                var transform = FindTransformByAvatarPath(avatarRoot, binding.path);
                if (transform == null)
                    return false;
                value = transform.gameObject.activeSelf ? 1f : 0f;
                return true;
            }

            var target = ResolveBindingTargetFromBinding(avatarRoot, binding);
            if (target == null)
                return false;

            int slotStart = binding.propertyName.IndexOf('[');
            if (slotStart >= 0)
            {
                int slotEnd = binding.propertyName.IndexOf(']');
                if (slotEnd > slotStart
                    && int.TryParse(binding.propertyName.Substring(slotStart + 1, slotEnd - slotStart - 1), out var slot)
                    && target is Renderer renderer)
                {
                    var materials = renderer.sharedMaterials; // cached: the property returns a copy per access
                    if (slot >= 0 && slot < materials.Length && materials[slot] != null)
                    {
                        var so = new SerializedObject(target);
                        var slots = so.FindProperty(binding.propertyName.Substring(0, slotStart));
                        if (slots != null && slot < slots.arraySize)
                        {
                            var element = slots.GetArrayElementAtIndex(slot).objectReferenceValue;
                            value = element != null ? element.GetInstanceID() : 0f;
                            return true;
                        }
                    }
                }
                return false;
            }

            var serialized = new SerializedObject(target);
            var property = serialized.FindProperty(binding.propertyName);
            return property != null && TryReadSerializedFloat(property, out value);
        }

        private static bool TryReadSerializedFloat(SerializedProperty property, out float value)
        {
            switch (property.propertyType)
            {
                case SerializedPropertyType.Float:
                    value = property.floatValue;
                    return true;
                case SerializedPropertyType.Integer:
                    value = property.intValue;
                    return true;
                case SerializedPropertyType.Boolean:
                    value = property.boolValue ? 1f : 0f;
                    return true;
                default:
                    value = 0f;
                    return false;
            }
        }

        private static UnityEngine.Object ResolveBindingTargetFromBinding(Transform avatarRoot, EditorCurveBinding binding)
        {
            var row = new BindingRow { path = binding.path, bindType = binding.type };
            return ResolveBindingTarget(avatarRoot, row);
        }

        /// <summary>The live scene's current material at the bound renderer's slot for a material swap
        /// binding (slot index parsed from the "m_Materials.Array.data[N]" property name).</summary>
        private static Material GetCurrentMaterialAt(Transform avatarRoot, BindingRow row)
        {
            if (ResolveBindingTarget(avatarRoot, row) is not Renderer renderer)
                return null;

            int start = row.propertyName.IndexOf('[');
            int end = row.propertyName.IndexOf(']');
            int slot = start >= 0 && end > start && int.TryParse(row.propertyName.Substring(start + 1, end - start - 1), out var parsed) ? parsed : 0;

            var materials = renderer.sharedMaterials; // cached: the property returns a copy per access
            return slot >= 0 && slot < materials.Length ? materials[slot] : null;
        }

        /// <summary>Get the layout rect for one row of the table (a single GetRect call for the whole row).</summary>
        private static Rect GetTableRowRect(float width)
        {
            return EditorGUILayout.GetControlRect(false, RowHeight, GUILayout.Width(width));
        }

        /// <summary>Shrink a row rect so cells don't fill the row padding (keep the height of the content, centered on the padding) and don't start at x=0 (offset by the indent).</summary>
        private static Rect GetTableCellRect(Rect rowRect)
        {
            return new Rect(rowRect.x + ColumnGrid.InnerIndent, rowRect.y + RowPadding, rowRect.width - ColumnGrid.InnerIndent, rowRect.height - RowPadding * 2f);
        }

        /// <summary>
        /// Draw the multi toggle as a table transposed compared to the preset manager's:
        /// the columns are the state's (their name + toggle value), the rows are the bindings of the states' clips.
        /// </summary>
        private void DrawMultiToggleTable(MultiToggleInfo info, Transform avatarRoot)
        {
            var columnWidths = BuildColumnWidths(info.states);
            var (pathWidth, propertyWidth) = BuildBindingColumnWidths(avatarRoot, info.rows);

            float rowWidth = ColumnGrid.InnerIndent + pathWidth + propertyWidth + ColumnPadding * 2f;
            for (int i = 0; i < columnWidths.Count; i++)
                rowWidth += columnWidths[i] + ColumnPadding;

            // header row: the path & property column labels, then one column per state
            var headerRect = GetTableRowRect(rowWidth);
            var headerCell = GetTableCellRect(headerRect);
            GUI.Label(new Rect(headerCell.x, headerCell.y, pathWidth, headerCell.height), "Path", EditorStyles.boldLabel);
            float headerX = headerCell.x + pathWidth + ColumnPadding;
            GUI.Label(new Rect(headerX, headerCell.y, propertyWidth, headerCell.height), "Property", EditorStyles.boldLabel);
            headerX += propertyWidth + ColumnPadding;
            var sceneDifferences = new StringBuilder();
            for (int i = 0; i < info.states.Count; i++)
            {
                var entry = info.states[i];
                var readable = true;
                var matchesScene = StateMatchesScene(info, entry, avatarRoot, readable, sceneDifferences);
                var stateLabel = $"{GetShortStateName(info.states, entry.name)} ({entry.toggleId})";
                var diffText = sceneDifferences.ToString();
                sceneDifferences.Clear();
                var diffTooltip = diffText.Length > 0 ? Environment.NewLine + "Differs from scene:" + Environment.NewLine + diffText : Environment.NewLine + "All values match the current scene";
                var tooltip = info.kind == ToggleKind.StateMachine
                    ? $"State: {entry.name}{Environment.NewLine}Value: {entry.toggleId}{Environment.NewLine}Clip: {entry.clip.name}{Environment.NewLine}Right-click: apply this clip's values to the avatar{diffTooltip}"
                    : $"Blend Tree: {info.treeStateName}{Environment.NewLine}Clip: {entry.name}{Environment.NewLine}Threshold: {entry.toggleId} (parameter: {info.toggleParameter}){Environment.NewLine}Right-click: apply this clip's values to the avatar{diffTooltip}";
                var headerContent = new GUIContent(stateLabel, tooltip);
                var stateHeaderRect = new Rect(headerX, headerCell.y, columnWidths[i], headerCell.height);

                var previousColor = GUI.contentColor;
                if (matchesScene)
                    GUI.contentColor = SceneMatchHeaderColor;
                GUI.Label(stateHeaderRect, headerContent, EditorStyles.boldLabel);
                GUI.contentColor = previousColor;

                if (Event.current.type == EventType.ContextClick && stateHeaderRect.Contains(Event.current.mousePosition))
                {
                    Event.current.Use();
                    var clip = entry.clip;
                    var menu = new GenericMenu();
                    menu.AddItem(new GUIContent("Apply To Avatar"), false, () => AV3ToggleBaker.ApplyToAvatar(clip, 0f, avatarRoot));
                    if (readable)
                        menu.AddItem(new GUIContent("Copy From Avatar"), false, () => CopyStateFromAvatar(info, entry, avatarRoot));
                    else
                        menu.AddDisabledItem(new GUIContent("Copy From Avatar (some values unreadable)"));
                    menu.ShowAsContext();
                }

                headerX += columnWidths[i] + ColumnPadding;
            }

            for (int i = 0; i < info.rows.Count; i++)
            {
                var rowRect = GetTableRowRect(rowWidth);
                DrawBindingRow(info, info.rows[i], columnWidths, pathWidth, propertyWidth, avatarRoot, rowRect);
            }
        }

        /// <summary>Draw every cell of one binding row at its calculated x &amp; width inside the row rect. Bool &amp; float cells are editable and write straight into the underlying clip's (constant) animation curves.</summary>
        private void DrawBindingRow(MultiToggleInfo info, BindingRow row, List<float> columnWidths,
            float pathWidth, float propertyWidth, Transform avatarRoot, Rect rowRect)
        {
            var cellRect = GetTableCellRect(rowRect);

            var pathContent = GetPathContent(row.path);
            var typeName = row.bindType == null ? "Unknown"
                : row.bindType == typeof(Transform) || row.bindType == typeof(GameObject) ? row.bindType.Name
                : typeof(Component).IsAssignableFrom(row.bindType) ? $"{row.bindType.Name} (Component)"
                : row.bindType.Name;
            var pathTooltip = new GUIContent(pathContent.text,
                $"{pathContent.text}{Environment.NewLine}{typeName}");
            var pathCell = new Rect(cellRect.x, cellRect.y, pathWidth, cellRect.height);
            UnityEngine.Object boundObject = ResolveBindingTarget(avatarRoot, row);
            if (boundObject != null)
            {
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUI.ObjectField(pathCell, boundObject, boundObject.GetType(), false);
                }
                EditorGUI.LabelField(pathCell, new GUIContent("", pathTooltip.tooltip));
            }
            else
            {
                GUI.Label(pathCell, pathTooltip);
            }

            var sourcePath = TryGetConstraintSourceTooltip(avatarRoot, row, out var sourceLabel, out var sourceTransform);
            var propertyLabel = sourceLabel ?? row.propertyName;
            var propertyTooltip = sourceLabel != null ? $"{row.propertyName}{Environment.NewLine}{sourcePath}" : null;

            float x = cellRect.x + pathWidth + ColumnPadding;
            var propertyRect = new Rect(x, cellRect.y, propertyWidth, cellRect.height);
            if (propertyTooltip != null)
                GUI.Label(propertyRect, new GUIContent(propertyLabel, propertyTooltip));
            else
                GUI.Label(propertyRect, propertyLabel);

            if (sourceTransform != null && ClickableRect(propertyRect))
            {
                EditorGUIUtility.PingObject(sourceTransform.gameObject);
            }

            x += propertyWidth + ColumnPadding;
            for (int i = 0; i < info.states.Count; i++)
            {
                var entry = info.states[i];
                var columnRect = new Rect(x, cellRect.y, columnWidths[i], cellRect.height);
                row.perState.TryGetValue(entry.clip.GetInstanceID(), out var cell);

                if (!cell.hasValue)
                {
                    GUI.Label(columnRect, new GUIContent("—", $"No such curve in {entry.clip.name}"));
                }
                else if (row.isObjectReference)
                {
                    if (row.isMaterialSwap)
                    {
                        SetRectTooltip(columnRect, $"Change '{row.propertyName}' in '{entry.name}'");
                        var material = EditorGUI.ObjectField(columnRect, cell.reference as Material, typeof(Material), false);
                        if (material != cell.reference)
                            SetClipObjectReferenceValue(entry.clip, row, material);
                    }
                    else
                    {
                        using (new EditorGUI.DisabledScope(true))
                        {
                            EditorGUI.ObjectField(columnRect, cell.reference, typeof(UnityEngine.Object), false);
                        }
                    }
                }
                else if (row.isBool)
                {
                    SetRectTooltip(columnRect, $"Toggle '{row.propertyName}' in '{entry.name}'");
                    using var changeScope = new EditorGUI.ChangeCheckScope();
                    var newValue = EditorGUI.Toggle(columnRect, cell.boolValue);
                    if (changeScope.changed)
                        SetClipCellValue(entry.clip, row, newValue ? 1f : 0f);
                }
                else
                {
                    SetRectTooltip(columnRect, $"Edit '{row.propertyName}' in '{entry.name}'");
                    var text = EditorGUI.DelayedTextField(columnRect, cell.display ?? "");
                    if (text != cell.display)
                    {
                        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                            SetClipCellValue(entry.clip, row, parsed);
                        else
                            GUI.FocusControl(null);
                    }
                }

                x += columnWidths[i] + ColumnPadding;
            }
        }

        /// <summary>Draw a tooltip over the given rect: an empty label carrying the tooltip is drawn on top of the control,
        /// since a control's own GUIContent tooltip only shows on its (empty) label and stays invisible otherwise.</summary>
        private static void SetRectTooltip(Rect controlRect, string tooltip)
        {
            if (string.IsNullOrEmpty(tooltip))
                return;
            GUI.Label(controlRect, new GUIContent("", tooltip));
        }

        /// <summary>
        /// Write a new value into the clip's curve for the row's binding, keeping all keys, their times and
        /// tangents (the curve just becomes a flat line at the new value). Each write is one undo group.
        /// </summary>
        private void SetClipCellValue(AnimationClip clip, BindingRow row, float value)
        {
            var binding = FindBinding(AnimationUtility.GetCurveBindings(clip), row);
            if (binding.path == null)
            {
                Debug.LogWarning($"[AV3 Toggle Multi] No matching curve binding '{row.propertyName}' in {clip.name}");
                return;
            }

            var curve = AnimationUtility.GetEditorCurve(clip, binding);
            if (curve == null)
            {
                Debug.LogWarning($"[AV3 Toggle Multi] Couldn't read the '{row.propertyName}' curve of {clip.name}");
                return;
            }

            var keys = curve.keys;
            var newKeys = new UnityEngine.Keyframe[keys.Length];
            for (int k = 0; k < keys.Length; k++)
            {
                var key = keys[k];
                key.value = value;
                newKeys[k] = key;
            }
            var newCurve = new AnimationCurve(newKeys);

            Undo.RecordObject(clip, "Multi Toggle Manager: Set Curve Value");
            AnimationUtility.SetEditorCurve(clip, binding, newCurve);
            EditorUtility.SetDirty(clip);
            Repaint();
        }

        /// <summary>
        /// Write a new reference into the clip's object reference curve for the row's binding, keeping all
        /// existing key times. Each write is one undo group.
        /// </summary>
        private void SetClipObjectReferenceValue(AnimationClip clip, BindingRow row, UnityEngine.Object value)
        {
            var binding = FindBinding(AnimationUtility.GetObjectReferenceCurveBindings(clip), row);
            if (binding.path == null)
            {
                Debug.LogWarning($"[AV3 Toggle Multi] No matching object reference binding '{row.propertyName}' in {clip.name}");
                return;
            }

            var keyframes = AnimationUtility.GetObjectReferenceCurve(clip, binding);
            if (keyframes == null)
            {
                Debug.LogWarning($"[AV3 Toggle Multi] Couldn't read the object reference curve '{row.propertyName}' of {clip.name}");
                return;
            }

            var newKeyframes = new ObjectReferenceKeyframe[keyframes.Length];
            for (int k = 0; k < keyframes.Length; k++)
            {
                var keyframe = keyframes[k];
                keyframe.value = value;
                newKeyframes[k] = keyframe;
            }

            Undo.RecordObject(clip, "Multi Toggle Manager: Set Material");
            AnimationUtility.SetObjectReferenceCurve(clip, binding, newKeyframes);
            EditorUtility.SetDirty(clip);
            Repaint();
        }

        /// <summary>
        /// Write every scene value readable into the clip of one multi-state entry: curve rows via their
        /// current scene float value, material swap rows via the current material assignment.
        /// </summary>
        private void CopyStateFromAvatar(MultiToggleInfo info, MultiToggleStateEntry entry, Transform avatarRoot)
        {
            var clip = entry.clip;
            foreach (var row in info.rows)
            {
                if (!row.perState.TryGetValue(clip.GetInstanceID(), out var cell) || !cell.hasValue || cell.isPPtr)
                    continue;

                if (row.isMaterialSwap)
                {
                    var material = GetCurrentMaterialAt(avatarRoot, row);
                    if (material != null)
                        SetClipObjectReferenceValue(clip, row, material);
                }
                else
                {
                    var bindings = AnimationUtility.GetCurveBindings(clip);
                    var binding = FindBinding(bindings, row);
                    if (binding.path == null)
                    {
                        Debug.LogWarning($"[AV3 Toggle Multi] No matching binding '{row.propertyName}' in {clip.name}");
                        continue;
                    }
                    if (!TryGetSceneFloatValue(avatarRoot, binding, out var value))
                    {
                        Debug.LogWarning($"[AV3 Toggle Multi] Could not read '{row.path}/{row.propertyName}' from the scene");
                        continue;
                    }
                    SetClipCellValue(clip, row, value);
                }
            }
        }

        private static string FormatValue(float value)
        {
            return (float)Mathf.RoundToInt(value) == value
                ? Mathf.RoundToInt(value).ToString(CultureInfo.InvariantCulture)
                : value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private void OnGUI()
        {
            var av = GetCurrentOrLastAvatarDescriptor(ref lastFoundAvatarDescriptor);
            var controller = av == null ? null : GetFxAnimatorController(av);

            // scanned before the header row: the Git Status label in it depends on the selection
            var toggles = controller == null ? null : FindMultiToggles(controller);
            MultiToggleInfo selectedInfo = null;
            if (toggles != null && toggles.Count > 0)
            {
                if (selectedToggleIndex < 0 || selectedToggleIndex >= toggles.Count)
                    selectedToggleIndex = 0;
                selectedInfo = toggles[selectedToggleIndex].info;
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Avatar", GUILayout.Width(46));
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUILayout.ObjectField(av, typeof(VRCAvatarDescriptor), true);
                }
                GUILayout.Space(8);
                EditorGUILayout.LabelField("Controller", GUILayout.Width(66));
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUILayout.ObjectField(controller, typeof(AnimatorController), true);
                }
                GUILayout.Space(8);
                DrawGitStatusLabel(GetMultiToggleGitAssets(controller, selectedInfo));
            }

            if (av == null)
            {
                EditorGUILayout.HelpBox("No VRC Avatar Descriptor found.", MessageType.Warning);
                return;
            }

            if (controller == null)
            {
                EditorGUILayout.HelpBox("No Animator Controller found in the FX base animation layer.", MessageType.Info);
                return;
            }

            if (toggles.Count == 0)
            {
                EditorGUILayout.HelpBox($"No multi toggles found in controller '{controller.name}'.\n" +
                    "A multi toggle state machine has a transition for each of its states pointing at it (an any-state transition) " +
                    "with a single int parameter == condition (all on the same parameter, different values per state). " +
                    "The states must have no transitions going out of them, and each state's motion must be a single animation clip " +
                    "(no blend tree) whose curves are all effectively constant.\n" +
                    "A 1d blend tree directly assigned as a state's motion also counts, when automatic thresholds are off, " +
                    "it has 2+ clip children (no nested trees) at strictly increasing integer thresholds, and every child clip's curves " +
                    "are all effectively constant.", MessageType.Info);
                return;
            }

            using (new EditorGUILayout.VerticalScope())
            {
                using var scroll = new EditorGUILayout.ScrollViewScope(scrollPos);
                scrollPos = scroll.scrollPosition;

                using (new EditorGUILayout.VerticalScope("box"))
                {
                    EditorGUILayout.LabelField("Multi Toggle", EditorStyles.boldLabel);
                    var options = toggles.Select(t =>
                        t.info.kind == ToggleKind.StateMachine
                            ? $"[SM] {t.path.Replace('/', '_')}  [param: {t.info.toggleParameter}, {t.info.states.Count} states]"
                            : $"[BT] {t.path.Replace('/', '_')}  [param: {t.info.toggleParameter}, {t.info.states.Count} clips]").ToArray();
                    selectedToggleIndex = EditorGUILayout.Popup("Toggle", selectedToggleIndex, options);
                }

                var info = selectedInfo;

                EditorGUILayout.Space(8);
                using (new EditorGUILayout.VerticalScope("box"))
                {
                    var kindLabel = info.kind == ToggleKind.StateMachine ? "states" : "clips";
                    EditorGUILayout.LabelField($"Multi Toggle Bindings  (parameter: {info.toggleParameter}, {info.states.Count} {kindLabel}, {info.rows.Count} bindings)", EditorStyles.boldLabel);

                    DrawMultiToggleTable(info, av.transform);
                }
            }
        }

        /// <summary>The project-root-relative paths & git repos of the multi toggle's controller & clips.</summary>
        private static List<(string displayName, string assetPath, string repoRoot)> GetMultiToggleGitAssets(AnimatorController controller, MultiToggleInfo info)
        {
            var assets = new List<(string displayName, string assetPath, string repoRoot)>();
            if (controller != null)
            {
                var (path, repoRoot) = ResolveAssetRepoInfo(AssetDatabase.GetAssetPath(controller));
                assets.Add((controller.name, path, repoRoot));
            }
            if (info == null)
                return assets;

            void AddClip(AnimationClip clip)
            {
                if (clip == null || assets.Any(a => a.assetPath == AssetDatabase.GetAssetPath(clip)))
                    return;
                var assetPath = AssetDatabase.GetAssetPath(clip);
                if (string.IsNullOrEmpty(assetPath))
                    return;
                var (path, repoRoot) = ResolveAssetRepoInfo(assetPath);
                assets.Add((clip.name, path, repoRoot));
            }

            foreach (var entry in info.states)
                AddClip(entry.clip);
            return assets;
        }

        [MenuItem("Tools/d4rkpl4y3r/AV3 Toggle Util/Multi Toggle Manager")]
        public static void AV3MultiToggleManagerMenuItem()
        {
            var window = GetWindow<MultiToggleManager>();
            window.titleContent = new GUIContent("d4rk Multi Toggle Manager");
            InitializeLatestAvatarDescriptor(ref window.lastFoundAvatarDescriptor);
            window.Show();
        }

        private void OnSelectionChange()
        {
            Repaint();
        }
    }
}
#endif