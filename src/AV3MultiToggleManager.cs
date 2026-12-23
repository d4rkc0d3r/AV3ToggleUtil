#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
        }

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

            // The owning controller declares the parameter types
            var parameters = controller?.parameters ?? Array.Empty<AnimatorControllerParameter>();
            var intParameters = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].type == AnimatorControllerParameterType.Int && !string.IsNullOrEmpty(parameters[i].name))
                    intParameters.Add(parameters[i].name);
            }

            // Every state contained directly in this machine (any-state transitions only target direct children here)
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

            // a multi toggle's states don't transition anywhere on their own (they're purely driven by the toggle)
            for (int i = 0; i < states.Count; i++)
            {
                var outgoing = states[i].transitions ?? Array.Empty<AnimatorStateTransition>();
                if (outgoing.Length > 0)
                    return null;
            }

            // The any-state transitions that target the machine's own states are its toggle transitions:
            // each must carry exactly one condition, an int parameter == value
            var targetInfo = new Dictionary<int, (int toggleId, string parameter)>(); // destination instance id -> info
            var anyTransitions = stateMachine.anyStateTransitions ?? Array.Empty<AnimatorStateTransition>();
            for (int i = 0; i < anyTransitions.Length; i++)
            {
                var transition = anyTransitions[i];
                if (transition == null || transition.destinationState == null)
                    continue; // exit transitions and other non-state targets aren't toggle transitions

                var destId = transition.destinationState.GetInstanceID();
                if (!stateIds.Contains(destId))
                    continue;

                var conditions = transition.conditions;
                if (conditions == null || conditions.Length != 1)
                    return null; // multiple (or zero) conditions disqualify

                var cond = conditions[0];
                if (cond.mode != AnimatorConditionMode.Equals
                    || string.IsNullOrEmpty(cond.parameter)
                    || !intParameters.Contains(cond.parameter))
                    return null; // the toggle condition must be an int parameter == check

                if (targetInfo.TryGetValue(destId, out var existing))
                {
                    if (!string.Equals(existing.parameter, cond.parameter, StringComparison.Ordinal))
                        return null;
                    continue; // same destination targeted twice -> rejected below (not every state is targeted)
                }

                targetInfo[destId] = (Mathf.RoundToInt(cond.threshold), cond.parameter);
            }

            // every state targeted exactly once, all with differently-valued conditions on the same int parameter
            if (targetInfo.Count != states.Count)
                return null;

            string toggleParameter = null;
            var usedIds = new HashSet<int>();
            foreach (var entry in targetInfo)
            {
                if (toggleParameter == null)
                    toggleParameter = entry.Value.parameter;
                else if (!string.Equals(toggleParameter, entry.Value.parameter, StringComparison.Ordinal))
                    return null; // transitions use different int parameters
                if (!usedIds.Add(entry.Value.toggleId))
                    return null; // two states use the same value
            }

            // every state's motion must be a single (no blend tree) AnimationClip with effectively constant curves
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
                    return null; // no motion, a blend tree, etc.

                if (!IsEffectivelyConstant(clip))
                    return null; // an animated (non-constant) curve disqualifies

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
                return null; // automatic thresholds aren't stable integer steps
            if (IsNormalizedBlendTree(tree))
                return null; // normalized values remap the thresholds, so they're no longer literal parameter values

            var children = tree.children ?? Array.Empty<ChildMotion>();
            if (children.Length < 2)
                return null; // a single child isn't a toggle

            float previousThreshold = float.NegativeInfinity;
            var seenThresholds = new HashSet<float>();
            for (int i = 0; i < children.Length; i++)
            {
                var child = children[i];
                if (!(child.motion is AnimationClip clip))
                    return null; // nested blend trees aren't supported

                if (float.IsNaN(child.threshold) || float.IsInfinity(child.threshold))
                    return null;

                // the thresholds must be exact (non fractional) and strictly increasing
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
                    return null; // an animated (non-constant) curve disqualifies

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
            // GetCurveBindings covers every non-PPtr curve (float, int, bool, quaternion) of the clip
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

        /// <summary>Add the clip's curve &amp; object reference bindings to the row set, filling this state's cell for each row.</summary>
        private static void CollectStateBindings(AnimationClip clip, int stateId, List<BindingRow> rows, Dictionary<string, int> rowIndexOf)
        {
            var bindings = AnimationUtility.GetCurveBindings(clip);
            for (int i = 0; i < bindings.Length; i++)
            {
                var binding = bindings[i];
                if (binding.isPPtrCurve)
                    continue; // texture / PPtr swaps aren't tracked yet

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

                // the curve is effectively constant (verified at detection), any key does
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (curve != null && curve.keys.Length > 0)
                {
                    float value = curve.keys[curve.keys.Length - 1].value;
                    rows[rowIndex].perState[stateId] = new BindingCell
                    {
                        hasValue = true,
                        // bools are rendered as checkboxes from boolValue, everything else as formatted text
                        boolValue = value != 0f,
                        display = rows[rowIndex].isBool ? null : FormatValue(value),
                    };
                    continue;
                }

                rows[rowIndex].perState[stateId] = default; // unresolvable curve value
            }

            var objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            for (int i = 0; i < objectBindings.Length; i++)
            {
                var binding = objectBindings[i];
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
                        isMaterialSwap = IsMaterialSwapBinding(binding),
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
                        continue; // only trees that are directly the motion of a state

                    if (!seenTrees.Add(tree.GetInstanceID()))
                        continue; // same tree assigned to multiple states -> one entry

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

        // Widths of the table columns (kept in consts for easy tweaking)
        // the state columns hold editable fields, so they're a bit wider than plain text would need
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

            return name; // no position where every name starts a word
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

                // use the displayed label (a constraint source row shows the source transform's name,
                // everything else shows the raw property name) so the column is wide enough for it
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
            for (int i = 0; i < info.states.Count; i++)
            {
                var entry = info.states[i];
                var tooltip = info.kind == ToggleKind.StateMachine
                    ? $"State: {entry.name}{Environment.NewLine}Value: {entry.toggleId}{Environment.NewLine}Clip: {entry.clip.name}{Environment.NewLine}Right-click: apply this clip's values to the avatar"
                    : $"Blend Tree: {info.treeStateName}{Environment.NewLine}Clip: {entry.name}{Environment.NewLine}Threshold: {entry.toggleId} (parameter: {info.toggleParameter}){Environment.NewLine}Right-click: apply this clip's values to the avatar";
                var headerContent = new GUIContent($"{GetShortStateName(info.states, entry.name)} ({entry.toggleId})", tooltip);
                var stateHeaderRect = new Rect(headerX, headerCell.y, columnWidths[i], headerCell.height);
                GUI.Label(stateHeaderRect, headerContent, EditorStyles.boldLabel);

                // right-clicking the column header bakes this state's clip into the live avatar (values at t=0)
                if (Event.current.type == EventType.ContextClick && stateHeaderRect.Contains(Event.current.mousePosition))
                {
                    Event.current.Use();
                    var clip = entry.clip;
                    var menu = new GenericMenu();
                    menu.AddItem(new GUIContent("Apply To Avatar"), false, () => AV3ToggleBaker.ApplyToAvatar(clip, 0f, avatarRoot));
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

            // the path column is the object the binding binds to (transform itself, or the bound component
            // on that transform, when it resolves), else the raw path text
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
                // display only: disabled so the reference can't be swapped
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

            // a source-slot curve of a VRC constraint shows the label with the source transform's name in
            // place of the slot; the tooltip keeps the raw property + full path
            var sourcePath = TryGetConstraintSourceTooltip(avatarRoot, row, out var sourceLabel, out var sourceTransform);
            var propertyLabel = sourceLabel ?? row.propertyName;
            var propertyTooltip = sourceLabel != null ? $"{row.propertyName}{Environment.NewLine}{sourcePath}" : null;

            float x = cellRect.x + pathWidth + ColumnPadding;
            var propertyRect = new Rect(x, cellRect.y, propertyWidth, cellRect.height);
            if (propertyTooltip != null)
                GUI.Label(propertyRect, new GUIContent(propertyLabel, propertyTooltip));
            else
                GUI.Label(propertyRect, propertyLabel);

            if (sourceTransform != null && ClickableLastRect())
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
                        // material swap binding: editable material field, writes the object reference curve into the clip
                        SetRectTooltip(columnRect, $"Change '{row.propertyName}' in '{entry.name}'");
                        var material = EditorGUI.ObjectField(columnRect, cell.reference as Material, typeof(Material), false);
                        if (material != cell.reference)
                            SetClipObjectReferenceValue(entry.clip, row, material);
                    }
                    else
                    {
                        // display only: the field shows the referenced asset, disabled so it can't write into the clip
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
                            GUI.FocusControl(null); // invalid number: clear the field so it shows the real value again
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
            var bindings = AnimationUtility.GetCurveBindings(clip);
            EditorCurveBinding binding = default;
            for (int i = 0; i < bindings.Length; i++)
            {
                if (bindings[i].path == row.path
                    && bindings[i].propertyName == row.propertyName
                    && bindings[i].type == row.bindType)
                {
                    binding = bindings[i];
                    break;
                }
            }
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

            // copy the keys, flatten them, then hand back a fresh curve so the undo snapshot stays valid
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
            var bindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            EditorCurveBinding binding = default;
            for (int i = 0; i < bindings.Length; i++)
            {
                if (bindings[i].path == row.path
                    && bindings[i].propertyName == row.propertyName
                    && bindings[i].type == row.bindType)
                {
                    binding = bindings[i];
                    break;
                }
            }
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