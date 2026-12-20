#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using d4rkpl4y3r.AvatarOptimizer.Extensions;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using BlendableLayer = VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer;
using d4rkpl4y3r.AvatarOptimizer.Util;

namespace d4rkpl4y3r.AvatarOptimizer
{
    // based on https://github.com/VRLabs/Avatars-3.0-Manager/blob/main/Editor/AnimatorCloner.cs
    public class AnimatorOptimizer
    {
        private string assetPath;
        private AnimatorController source;
        private AnimatorController target;
        private Dictionary<AnimatorState, AnimatorState> stateMap = new Dictionary<AnimatorState, AnimatorState>();
        private Dictionary<AnimatorStateMachine, AnimatorStateMachine> stateMachineMap = new Dictionary<AnimatorStateMachine, AnimatorStateMachine>();
        private Dictionary<int, int> fxLayerMap = new Dictionary<int, int>();
        private HashSet<int> layersToMerge = new HashSet<int>();
        private HashSet<int> layersToDestroy = new HashSet<int>();
        private HashSet<string> boolsToChangeToFloat = new HashSet<string>();
        private HashSet<string> intsToChangeToFloat = new HashSet<string>();
        private List<(EditorCurveBinding binding, float value)> constantCurvesToAdd = new List<(EditorCurveBinding binding, float value)>();
        private Dictionary<int, List<(EditorCurveBinding binding, float value)>> restingValues = new();
        private Dictionary<int, StateSelector> stateSelectors = new();
        private HashSet<string> zeroOneParameters = new();
        private int mergedLayerPosition = -1;
        private bool isFxLayer = false;
        private List<(string msg, int indent)> logMessages;
        private string mergedLayersParameter = "SynthosFxOptimizer_MergedLayers_Weight";
        private bool deleteUnusedParameters = true;
        private HashSet<string> usedParameters = new HashSet<string>();

        private AnimatorOptimizer(AnimatorController target, AnimatorController source, string path)
        {
            this.target = target;
            this.source = source;
            assetPath = path;
        }

        public static AnimatorController Run(AnimatorController source, string path, Dictionary<int, int> fxLayerMap, List<(string msg, int indent)> logMessages, bool deleteUnusedParameters = true, List<int> layersToMerge = null, List<int> layersToDestroy = null, List<(EditorCurveBinding binding, float value)> constantCurvesToAdd = null, Dictionary<int, List<(EditorCurveBinding binding, float value)>> restingValues = null, int mergedLayerPosition = -1, Dictionary<int, StateSelector> stateSelectors = null, HashSet<string> zeroOneParameters = null)
        {
            var target = new AnimatorController();
            target.name = $"{source.name}(Optimized)";
            using (new Profiler.Section($"AnimatorOptimizer.CreateAsset"))
            {
                if (AssetDatabase.GetMainAssetTypeAtPath(path) != typeof(BinarySerializationSO))
                    CreateControllerAsset(path);
                AssetDatabase.AddObjectToAsset(target, path);
            }
            var optimizer = new AnimatorOptimizer(target, source, path);
            optimizer.fxLayerMap = new Dictionary<int, int>(fxLayerMap);
            optimizer.layersToMerge = new HashSet<int>(layersToMerge ?? new());
            optimizer.layersToDestroy = new HashSet<int>(layersToDestroy ?? new());
            optimizer.isFxLayer = constantCurvesToAdd != null;
            optimizer.constantCurvesToAdd = constantCurvesToAdd ?? new();
            optimizer.restingValues = restingValues ?? new();
            optimizer.stateSelectors = stateSelectors ?? new();
            optimizer.zeroOneParameters = zeroOneParameters ?? new();
            optimizer.mergedLayerPosition = mergedLayerPosition;
            optimizer.logMessages = logMessages;
            optimizer.deleteUnusedParameters = deleteUnusedParameters;
            return optimizer.Run();
        }

        // Creates the empty file Run adds the controller copy to. Call it outside AssetDatabase.StartAssetEditing,
        // see the comment where SynthosFxOptimizer copies the controllers.
        public static string CreateControllerAsset(string path)
        {
            AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<BinarySerializationSO>(), path);
            return path;
        }

        public class Transition
        {
            public AnimatorState destinationState;
            public AnimatorCondition[] conditions;
            public bool mute;
            public bool solo;
            public float duration;
            public bool hasExitTime;
            public float exitTime;
        }

        // A layer whose current state only depends on the value of one parameter, as the children of the 1D blend tree that replaces it.
        public class StateSelector
        {
            public string parameter;
            public List<(float threshold, AnimatorState state)> children;
        }

        public static List<Transition> GetNonEntryTransitions(AnimatorStateMachine sm)
        {
            List<Transition> transitions = new();
            foreach (var t in sm.anyStateTransitions.Concat(sm.states.SelectMany(s => s.state.transitions)))
            {
                transitions.Add(new() {
                    destinationState = t.isExit ? sm.defaultState : t.destinationState,
                    conditions = t.conditions,
                    mute = t.mute,
                    solo = t.solo,
                    duration = t.duration,
                    hasExitTime = t.hasExitTime,
                    exitTime = t.exitTime
                });
            }
            return transitions;
        }

        // A 2 state toggle on a bool that is only ever 0 or 1 whose off state is empty: its on clip weighted by the bool gives the same result,
        // at 0 the child writes nothing and the layers below show through like they did through the empty state. No resting values needed.
        public static bool TryGetDirectToggle(AnimatorStateMachine sm, HashSet<string> zeroOneParameters, out int onIndex, out string parameter)
        {
            onIndex = -1;
            parameter = null;
            var states = sm.states;
            if (zeroOneParameters == null || states.Length != 2)
                return false;
            var transitions = GetNonEntryTransitions(sm);
            var singleIndex = transitions.Count(x => x.destinationState == states[0].state) == 1 ? 0 : 1;
            var singleConditions = transitions.FirstOrDefault(c => c.destinationState == states[singleIndex].state)?.conditions;
            if (singleConditions == null || singleConditions.Length != 1 || !zeroOneParameters.Contains(singleConditions[0].parameter)
                || (singleConditions[0].mode != AnimatorConditionMode.If && singleConditions[0].mode != AnimatorConditionMode.IfNot))
                return false;
            int on = singleConditions[0].mode == AnimatorConditionMode.If ? singleIndex : 1 - singleIndex;
            if (!IsNullOrEmpty(states[1 - on].state.motion) || IsNullOrEmpty(states[on].state.motion))
                return false;
            onIndex = on;
            parameter = singleConditions[0].parameter;
            return true;
        }

        // Unity's AddTransition/AddCondition/AddStateMachineBehaviour helpers record a full undo snapshot of the
        // state or state machine they change. Nobody can undo the build copy, and the undo history keeps growing
        // across builds in one editor session, making every following build slower (batch uploads especially).
        // pushUndo is internal; if a Unity version doesn't have it, the copy just records undo like before.
        private static readonly System.Reflection.PropertyInfo[] pushUndoProperties = new[] {
                typeof(AnimatorState), typeof(AnimatorStateMachine), typeof(AnimatorTransitionBase)
            }.Select(t => t.GetProperty("pushUndo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
            .ToArray();
        private static void DisableUndo(Object o)
        {
            var property = pushUndoProperties.FirstOrDefault(p => p != null && p.DeclaringType.IsInstanceOfType(o));
            property?.SetValue(o, false);
        }

        private void AddToAsset(Object o)
        {
            using var _ = new Profiler.Section("AnimatorOptimizer.AddToAsset()");
            AssetDatabase.AddObjectToAsset(o, assetPath);
        }

        private void MarkParameterUsed(string paramName)
        {
            if (!string.IsNullOrEmpty(paramName))
                usedParameters.Add(paramName);
        }

        private readonly List<AnimatorControllerLayer> layersToAdd = new();
        private readonly HashSet<string> layerNames = new();
        private void AddLayer(AnimatorControllerLayer layer, int insertAt = -1)
        {
            using var _ = new Profiler.Section($"AnimatorOptimizer.AddLayer");
            var candidateName = layer.name;
            int suffix = 1;
            while (layerNames.Contains(candidateName))
            {
                candidateName = $"{layer.name}_{suffix++}";
            }
            layer.name = candidateName;
            layerNames.Add(layer.name);
            if (insertAt >= 0 && insertAt < layersToAdd.Count)
                layersToAdd.Insert(insertAt, layer);
            else
                layersToAdd.Add(layer);
        }

        private AnimatorController Run() {
            var sourceLayers = source.layers;
            var sourceParameters = source.parameters;
            HashSet<string> intParameters = sourceParameters.Where(x => x.type == AnimatorControllerParameterType.Int).Select(x => x.name).ToHashSet();
            HashSet<string> boolParameters = sourceParameters.Where(x => x.type == AnimatorControllerParameterType.Bool).Select(x => x.name).ToHashSet();

            using (new Profiler.Section($"AnimatorOptimizer.CheckParameters"))
            for (int i = 0; i < sourceLayers.Length; i++) {
                if (layersToMerge.Contains(i) && sourceLayers[i].stateMachine.states.Length >= 2) {
                    foreach (var condition in sourceLayers[i].stateMachine.EnumerateAllTransitions().SelectMany(x => x.conditions)) {
                        if (intParameters.Contains(condition.parameter)) {
                            intsToChangeToFloat.Add(condition.parameter);
                        } else if (boolParameters.Contains(condition.parameter)) {
                            boolsToChangeToFloat.Add(condition.parameter);
                        }
                    }
                }
            }

            if (layersToMerge.Count > 0 || constantCurvesToAdd.Count > 0)
            {
                mergedLayersParameter = source.MakeUniqueParameterName(mergedLayersParameter);
            }

            var syncedLayers = new List<(AnimatorControllerLayer layer, AnimatorControllerLayer old)>();
            using (new Profiler.Section($"AnimatorOptimizer.CloneLayers"))
            {
                for (int i = 0; i < sourceLayers.Length; i++)
                {
                    if (layersToMerge.Contains(i) || layersToDestroy.Contains(i))
                        continue;
                    AnimatorControllerLayer newL = CloneLayer(sourceLayers[i], i == 0);
                    newL.name = newL.name;
                    newL.stateMachine.name = newL.name;
                    AddLayer(newL);
                    if (newL.syncedLayerIndex >= 0)
                        syncedLayers.Add((newL, sourceLayers[i]));
                }
            }

            if (syncedLayers.Count > 0)
            {
                // the layers aren't in the controller yet, so their positions can still change
                foreach (var (layer, old) in syncedLayers)
                {
                    CloneOverrideMotions(layer, old);
                }
            }

            using (new Profiler.Section($"AnimatorOptimizer.MergeLayers"))
            {
                MergeLayers();
            }

            using (new Profiler.Section($"AnimatorOptimizer.AddLayer"))
            {
                target.layers = target.layers.Concat(layersToAdd).ToArray();
            }

            using (new Profiler.Section($"AnimatorOptimizer.AddParameter"))
            {
                var parameters = new List<AnimatorControllerParameter>(target.parameters);
                var existingTargetParameters = new HashSet<string>(parameters.Select(x => x.name));
                IEnumerable<string> parameterNames = deleteUnusedParameters ? (IEnumerable<string>)usedParameters : sourceParameters.Select(x => x.name);
                foreach (var paramName in parameterNames)
                {
                    var p = sourceParameters.FirstOrDefault(x => x.name == paramName);
                    if (p == null) continue;
                    bool boolToFloat = boolsToChangeToFloat.Contains(p.name);
                    bool intToFloat = intsToChangeToFloat.Contains(p.name);
                    var newP = new AnimatorControllerParameter {
                        name = p.name,
                        type = (boolToFloat || intToFloat) ? AnimatorControllerParameterType.Float : p.type,
                        defaultBool = p.defaultBool,
                        defaultFloat = boolToFloat ? (p.defaultBool ? 1f : 0f) : intToFloat ? (float)p.defaultInt : p.defaultFloat,
                        defaultInt = p.defaultInt
                    };
                    if (existingTargetParameters.Add(newP.name))
                        parameters.Add(newP);
                }

                if (layersToMerge.Count > 0 || constantCurvesToAdd.Count > 0)
                {
                    parameters.Add(new AnimatorControllerParameter {
                        name = mergedLayersParameter,
                        type = AnimatorControllerParameterType.Float,
                        defaultFloat = 1f,
                        defaultBool = true,
                        defaultInt = 1
                    });
                }
                target.parameters = parameters.ToArray();
            }

            if (deleteUnusedParameters)
            {
                var deletedParameters = sourceParameters.Select(x => x.name).Where(x => !usedParameters.Contains(x)).ToList();
                if (deletedParameters.Count > 0)
                {
                    logMessages.Add(($"Deleted unused parameters ({deletedParameters.Count}):", 0));
                    foreach (var param in deletedParameters)
                    {
                        logMessages.Add(($"{param}", 1));
                    }
                }
            }

            using (new Profiler.Section($"AnimatorOptimizer.PersistSubObjects"))
            {
                var persisted = PersistSubObjects();
                if (persisted.Count > 0)
                {
                    var examples = string.Join(", ", persisted.Take(5));
                    var message = $"{persisted.Count} objects of '{source.name}' were not in the controller asset and got added afterwards ({examples}). They would have been missing from the upload, please report this.";
                    Debug.LogWarning($"SynthosFxOptimizer: {message}");
                    logMessages.Add(($"Warning: {message}", 0));
                }
            }

            EditorUtility.SetDirty(target);

            return target;
        }

        // Safety net: Unity's AddTransition / AddStateMachineBehaviour helpers only put what they create into the controller
        // file if the state already has an asset path (see CreateControllerAsset). Anything they left out works in the editor
        // but would be missing from the saved controller and the upload, so it gets added here. Normally this finds nothing.
        private List<string> PersistSubObjects()
        {
            var persisted = new List<string>();
            var visited = new HashSet<Object>();
            string currentLayer = null;
            void Persist(Object o, bool hide)
            {
                if (o == null || !visited.Add(o) || EditorUtility.IsPersistent(o))
                    return;
                if (hide)
                    o.hideFlags |= HideFlags.HideInHierarchy;
                AddToAsset(o);
                persisted.Add($"{o.GetType().Name} '{o.name}' in layer '{currentLayer}'");
            }
            void PersistMotion(Motion motion)
            {
                if (motion is not BlendTree tree || visited.Contains(tree))
                    return;
                Persist(tree, true);
                foreach (var child in tree.children)
                    PersistMotion(child.motion);
            }
            void PersistStateMachine(AnimatorStateMachine sm)
            {
                if (sm == null || visited.Contains(sm))
                    return;
                Persist(sm, false);
                foreach (var b in sm.behaviours)
                    Persist(b, true);
                foreach (var t in sm.anyStateTransitions)
                    Persist(t, true);
                foreach (var t in sm.entryTransitions)
                    Persist(t, true);
                foreach (var child in sm.stateMachines)
                {
                    foreach (var t in sm.GetStateMachineTransitions(child.stateMachine))
                        Persist(t, true);
                    PersistStateMachine(child.stateMachine);
                }
                foreach (var child in sm.states)
                {
                    var state = child.state;
                    Persist(state, false);
                    foreach (var b in state.behaviours)
                        Persist(b, true);
                    foreach (var t in state.transitions)
                        Persist(t, true);
                    PersistMotion(state.motion);
                }
            }
            foreach (var layer in target.layers)
            {
                currentLayer = layer.name;
                PersistStateMachine(layer.stateMachine);
            }
            return persisted;
        }

        private AnimationClip CloneAndFlipCurves(AnimationClip clip)
        {
            var newClip = GameObject.Instantiate(clip);
            newClip.name = $"{clip.name}(Flipped)";
            newClip.ClearCurves();
            newClip.hideFlags = HideFlags.HideInHierarchy;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                curve = new AnimationCurve(curve.keys.Select(x => new Keyframe(x.time, 1 - x.value, -x.inTangent, -x.outTangent)).ToArray());
                AnimationUtility.SetEditorCurve(newClip, binding, curve);
            }
            AddToAsset(newClip);
            return newClip;
        }

        // The clip an empty (write defaults) toggle state turns into: every binding of the other state's clip held at the value
        // the property has while the layer doesn't animate it (see SynthosFxOptimizer.TryGetRestingValue).
        private AnimationClip CreateRestingClip(int sourceLayerIndex, AnimationClip otherClip)
        {
            if (!restingValues.TryGetValue(sourceLayerIndex, out var values))
            {
                logMessages.Add(($"No resting values for layer {sourceLayerIndex}, assuming 0/1 toggle values", 0));
                return CloneAndFlipCurves(otherClip);
            }
            var newClip = new AnimationClip() {
                hideFlags = HideFlags.HideInHierarchy,
                name = $"{otherClip.name}(Resting)",
                frameRate = 60,
                wrapMode = WrapMode.Default
            };
            foreach (var (binding, value) in values)
            {
                AnimationUtility.SetEditorCurve(newClip, binding, new AnimationCurve(new Keyframe(0, value)));
            }
            AddToAsset(newClip);
            return newClip;
        }

        private AnimationClip CloneFromTime(AnimationClip clip, float time, string name = null)
        {
            var newClip = GameObject.Instantiate(clip);
            newClip.name = name ?? $"{clip.name}(From {time})";
            newClip.ClearCurves();
            newClip.hideFlags = HideFlags.HideInHierarchy;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                AnimationUtility.SetEditorCurve(newClip, binding, new AnimationCurve(new Keyframe[] { new Keyframe(0, curve.Evaluate(time)) }));
            }
            AddToAsset(newClip);
            return newClip;
        }

        public static bool IsNullOrEmpty(Motion motion)
        {
            return motion == null || (motion is AnimationClip clip && clip.empty);
        }

        public static bool IsConstantCurve(AnimationCurve curve)
        {
            return curve.keys.All(k => k.value == curve.keys[0].value);
        }

        public static bool IsClipConstant(AnimationClip clip)
        {
            return AnimationUtility.GetCurveBindings(clip).All(b => IsConstantCurve(AnimationUtility.GetEditorCurve(clip, b)))
                && AnimationUtility.GetObjectReferenceCurveBindings(clip).All(b => {
                    var keys = AnimationUtility.GetObjectReferenceCurve(clip, b);
                    return keys.All(k => k.value == keys[0].value);
                });
        }

        // true if anything in the motion changes over time
        public static bool IsMotionMoving(Motion motion)
        {
            return motion != null && motion.EnumerateAllClips().Any(c => !IsClipConstant(c));
        }

        // Normalized times at which a motion time clip has to be sampled so that a 1D blend tree over those samples gives exactly the
        // clip's values, or null if there aren't any. That is the case when every curve is straight between its keys (tangents equal the
        // slope), since the tree interpolates linearly between neighbouring samples. Both clamp the time to 0..1 when not looping.
        // Rotations are left out because a tree blends them as quaternions.
        public static float[] GetExactMotionTimePoints(AnimationClip clip)
        {
            if (AnimationUtility.GetAnimationClipSettings(clip).loopTime || AnimationUtility.GetObjectReferenceCurveBindings(clip).Length > 0)
                return null;
            var bindings = AnimationUtility.GetCurveBindings(clip);
            if (bindings.Any(b => b.type == typeof(Transform) && !b.propertyName.StartsWithSimple("m_LocalPosition") && !b.propertyName.StartsWithSimple("m_LocalScale")))
                return null;
            var curves = bindings.Select(b => AnimationUtility.GetEditorCurve(clip, b)).ToArray();
            var keyTimes = curves.SelectMany(c => c.keys.Select(k => k.time)).ToList();
            float length = keyTimes.Count > 0 ? keyTimes.Max() : 0;
            if (length <= 0 || keyTimes.Min() < 0 || Mathf.Abs(clip.length - length) > 1e-4f)
                return null;
            foreach (var keys in curves.Select(c => c.keys))
            {
                for (int j = 1; j < keys.Length; j++)
                {
                    float slope = (keys[j].value - keys[j - 1].value) / (keys[j].time - keys[j - 1].time);
                    float tolerance = 1e-4f * Mathf.Max(1, Mathf.Abs(slope));
                    if (!(Mathf.Abs(keys[j - 1].outTangent - slope) <= tolerance && Mathf.Abs(keys[j].inTangent - slope) <= tolerance))
                        return null;
                }
            }
            var points = keyTimes.Select(t => t / length).Append(0).Append(1).Distinct().OrderBy(x => x).ToArray();
            return points.Length <= 32 ? points : null;
        }

        // Every clip in the merged tree is 0 seconds long, so the tree has no duration for the one clip that moves to be slowed down by.
        private readonly Dictionary<AnimationClip, AnimationClip> zeroLengthClips = new();
        private AnimationClip ToZeroLengthClip(AnimationClip clip)
        {
            if (clip.length == 0 || !IsClipConstant(clip))
                return clip;
            if (zeroLengthClips.TryGetValue(clip, out var cached))
                return cached;
            var newClip = GameObject.Instantiate(clip);
            newClip.name = clip.name;
            newClip.ClearCurves();
            newClip.hideFlags = HideFlags.HideInHierarchy;
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                AnimationUtility.SetObjectReferenceCurve(newClip, binding, null);
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                if (keys.Length > 0)
                    AnimationUtility.SetObjectReferenceCurve(newClip, binding, new[] { new ObjectReferenceKeyframe { time = 0, value = keys[0].value } });
            }
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var keys = AnimationUtility.GetEditorCurve(clip, binding).keys;
                if (keys.Length > 0)
                    AnimationUtility.SetEditorCurve(newClip, binding, new AnimationCurve(new Keyframe(0, keys[0].value)));
            }
            AddToAsset(newClip);
            return zeroLengthClips[clip] = newClip;
        }

        private Motion ToZeroLengthMotion(Motion motion)
        {
            if (motion is AnimationClip clip)
                return ToZeroLengthClip(clip);
            if (motion is BlendTree tree)
            {
                var children = tree.children;
                bool changed = false;
                for (int i = 0; i < children.Length; i++)
                {
                    var newMotion = ToZeroLengthMotion(children[i].motion);
                    if (newMotion != children[i].motion)
                    {
                        children[i].motion = newMotion;
                        changed = true;
                    }
                }
                if (changed)
                    tree.children = children;
            }
            return motion;
        }

        private void MergeLayers() {
            if (layersToMerge.Count == 0 && constantCurvesToAdd.Count == 0) {
                return;
            }
            MarkParameterUsed(mergedLayersParameter);
            var directBlendTree = new BlendTree() {
                hideFlags = HideFlags.HideInHierarchy,
                name = "MergedToggles",
                blendType = BlendTreeType.Direct
            };
            var motions = new List<ChildMotion>();
            BlendTree CreateBlendTree(string param, ChildMotion[] children, string name = null) {
                MarkParameterUsed(param);
                var tree = new BlendTree() {
                    hideFlags = HideFlags.HideInHierarchy,
                    name = name ?? param,
                    blendType = BlendTreeType.Simple1D,
                    useAutomaticThresholds = children.All(c => c.threshold == 0f),
                    maxThreshold = children.All(c => c.threshold == 0f) ? 1f : children.Max(c => c.threshold),
                    minThreshold = children.All(c => c.threshold == 0f) ? 0f : children.Min(c => c.threshold),
                    blendParameter = param,
                    children = children.Select(x => new ChildMotion() { motion = x.motion, timeScale = 1f, threshold = x.threshold}).ToArray()
                };
                AddToAsset(tree);
                return tree;
            }
            var motionTimeSampleCount = AvatarOptimizerSettings.MotionTimeApproximationSampleCount;
            var motionTimeSamplePoints = Enumerable.Range(0, motionTimeSampleCount).Select(x => (float)x / (motionTimeSampleCount - 1)).ToArray();
            Motion ConvertStateToMotion(AnimatorState s, bool negativeSpeedToggle) {
                if (s.motion is BlendTree tree) {
                    // CloneBlendTree only adds the child trees to the asset, the top one is up to the caller
                    var treeCopy = CloneBlendTree(null, tree);
                    treeCopy.hideFlags = HideFlags.HideInHierarchy;
                    AddToAsset(treeCopy);
                    return treeCopy;
                } else if (s.motion is AnimationClip clip) {
                    (AnimationCurve curve, bool isEulerAngleBinding)[] curves = AnimationUtility.GetCurveBindings(clip)
                        .Select(binding => (AnimationUtility.GetEditorCurve(clip, binding), binding.propertyName.Contains("localEulerAngles"))).ToArray();
                    var keys = curves.SelectMany(x => x.curve.keys.Select(k => k.time)).Distinct().ToArray();
                    float maxKeyframeTime = keys.Length > 0 ? keys.Max() : 0;
                    if (negativeSpeedToggle) {
                        return CloneFromTime(clip, s.speed > 0 ? maxKeyframeTime : 0, clip.name);
                    }
                    if (!s.timeParameterActive || maxKeyframeTime == 0) {
                        return clip;
                    }
                    var exactPoints = GetExactMotionTimePoints(clip);
                    if (exactPoints != null) {
                        return CreateBlendTree(s.timeParameter, exactPoints.Select(x => new ChildMotion() {
                            motion = CloneFromTime(clip, x * maxKeyframeTime, $"{clip.name} ({Mathf.RoundToInt(x * 100)}%)"),
                            threshold = x }).ToArray());
                    }
                    var interpolationPoints = motionTimeSamplePoints
                        .Concat(keys.Select(t => t / maxKeyframeTime))
                        .Distinct()
                        .OrderBy(x => x)
                        .ToList();
                    bool removedSomePoint = true;
                    while (removedSomePoint) {
                        removedSomePoint = false;
                        for (int i = 1; i < interpolationPoints.Count - 1; i++) {
                            var timeA = interpolationPoints[i - 1] * maxKeyframeTime;
                            var timeB = interpolationPoints[i + 1] * maxKeyframeTime;
                            var timeCandidate = interpolationPoints[i] * maxKeyframeTime;
                            bool allClose = true;
                            foreach (var curve in curves) {
                                var valueA = curve.curve.Evaluate(timeA);
                                var valueB = curve.curve.Evaluate(timeB);
                                var valueCandidate = curve.curve.Evaluate(timeCandidate);
                                var valueInterpolated = Mathf.Lerp(valueA, valueB, (timeCandidate - timeA) / (timeB - timeA));
                                var threshold = 0.01f * Mathf.Max(Mathf.Abs(valueA), Mathf.Abs(valueB), 1e-6f);
                                if ((Mathf.Abs(valueCandidate - valueInterpolated) > threshold)
                                    || (curve.isEulerAngleBinding && Mathf.Abs(valueA - valueB) > 90.5f)) {
                                    allClose = false;
                                    break;
                                }
                            }
                            if (allClose) {
                                interpolationPoints.RemoveAt(i);
                                removedSomePoint = true;
                            }
                        }
                    }
                    var childMotions = interpolationPoints.Select(x => new ChildMotion() {
                        motion = CloneFromTime(clip, x * maxKeyframeTime, $"{clip.name} ({Mathf.RoundToInt(x * 100)}%)"),
                        threshold = x }).ToArray();
                    return CreateBlendTree(s.timeParameter, childMotions);
                }
                return s.motion;
            }
            var sourceLayers = source.layers;
            var directWeightedToggles = new List<string>();
            foreach (var i in layersToMerge) {
                var layer = sourceLayers[i].stateMachine;
                var layerStates = layer.states;
                Motion layerMotion = null;
                string weightParameter = mergedLayersParameter;
                bool negativeSpeedToggle = layerStates.Length == 2
                    && layerStates.Any(s => s.state.speed < 0)
                    && layerStates[0].state.motion == layerStates[1].state.motion;
                if (stateSelectors.TryGetValue(i, out var selector)) {
                    var selectedStates = selector.children.Select(c => c.state).Distinct().ToList();
                    var stateMotions = selectedStates.ToDictionary(s => s, s => ConvertStateToMotion(s, false));
                    var onClip = stateMotions.Values.FirstOrDefault(m => !IsNullOrEmpty(m)) as AnimationClip;
                    foreach (var s in selectedStates.Where(s => IsNullOrEmpty(stateMotions[s])))
                        stateMotions[s] = CreateRestingClip(i, onClip);
                    layerMotion = selectedStates.Count == 1
                        ? stateMotions[selectedStates[0]]
                        : CreateBlendTree(selector.parameter, selector.children.Select(c => new ChildMotion() { motion = stateMotions[c.state], threshold = c.threshold }).ToArray());
                } else if (layerStates.Length == 2) {
                    var layerMotions = layerStates.Select(x => ConvertStateToMotion(x.state, negativeSpeedToggle)).ToArray();
                    var transitions = GetNonEntryTransitions(layer);
                    var singleIndex = transitions.Count(x => x.destinationState == layerStates[0].state) == 1 ? 0 : 1;
                    var singleConditions = transitions.First(c => c.destinationState == layerStates[singleIndex].state).conditions;
                    // skips the 1D tree and the resting clip, which makes the merged layer cheaper
                    if (TryGetDirectToggle(layer, zeroOneParameters, out int onIndex, out var toggleParameter))
                    {
                        layerMotion = layerMotions[onIndex];
                        weightParameter = toggleParameter;
                        MarkParameterUsed(weightParameter);
                        directWeightedToggles.Add(sourceLayers[i].name);
                    }
                    if (layerMotion == null) {
                        if (IsNullOrEmpty(layerMotions[0]))
                            layerMotions[0] = CreateRestingClip(i, layerMotions[1] as AnimationClip);
                        if (IsNullOrEmpty(layerMotions[1]))
                            layerMotions[1] = CreateRestingClip(i, layerMotions[0] as AnimationClip);
                        var andMotion = layerMotions[singleIndex];
                        var orMotion = layerMotions[1 - singleIndex];
                        foreach (var condition in singleConditions)
                        {
                            var innerTreeMotions = new ChildMotion[2] {
                                new() { motion = orMotion },
                                new() { motion = andMotion },
                            };
                            var param = source.parameters.FirstOrDefault(x => x.name == condition.parameter);
                            if (condition.mode == AnimatorConditionMode.IfNot)
                            {
                                innerTreeMotions = innerTreeMotions.Reverse().ToArray();
                            }
                            if (param.type == AnimatorControllerParameterType.Float)
                            {
                                innerTreeMotions[0].threshold = innerTreeMotions[1].threshold = condition.threshold;
                                if (condition.mode == AnimatorConditionMode.Less)
                                {
                                    innerTreeMotions = innerTreeMotions.Reverse().ToArray();
                                }
                                innerTreeMotions[0].threshold -= 0.001f;
                                innerTreeMotions[1].threshold += 0.001f;
                            }
                            else if (param.type == AnimatorControllerParameterType.Int)
                            {
                                innerTreeMotions[0].threshold = innerTreeMotions[1].threshold = condition.threshold + 0.5f;
                                if (condition.mode == AnimatorConditionMode.Less)
                                {
                                    innerTreeMotions[0].threshold = innerTreeMotions[1].threshold = condition.threshold - 0.5f;
                                    innerTreeMotions = innerTreeMotions.Reverse().ToArray();
                                }
                                innerTreeMotions[0].threshold -= 0.25f;
                                innerTreeMotions[1].threshold += 0.25f;
                            }
                            andMotion = CreateBlendTree(condition.parameter, innerTreeMotions);
                        }
                        layerMotion = andMotion;
                    }
                } else if (layerStates.Length == 1) {
                    layerMotion = ConvertStateToMotion(layerStates[0].state, negativeSpeedToggle);
                } else {
                    var transitions = layer.anyStateTransitions.OrderBy(x => x.conditions[0].threshold).ToArray();
                    var layerMotions = transitions.Select(x => ConvertStateToMotion(x.destinationState, negativeSpeedToggle)).ToArray();
                    layerMotion = CreateBlendTree(transitions[0].conditions[0].parameter, layerMotions.Select((x, index) => new ChildMotion() { motion = x, threshold = index}).ToArray());
                }
                // a layer that changes over time keeps its own clip lengths (its timing depends on them), it is the only one allowed to move
                if (!(layerStates.Length == 1 && IsMotionMoving(layerMotion)))
                    layerMotion = ToZeroLengthMotion(layerMotion);
                // a direct weighted on clip is the original clip, which keeps its name
                if (weightParameter == mergedLayersParameter)
                    layerMotion.name = sourceLayers[i].name;
                motions.Add(new ChildMotion() {
                    motion = layerMotion,
                    directBlendParameter = weightParameter,
                    timeScale = 1f
                });
            }
            if (directWeightedToggles.Count > 0)
            {
                logMessages.Add(($"Toggles weighted by their bool in the merged layer ({directWeightedToggles.Count}):", 0));
                directWeightedToggles.ForEach(name => logMessages.Add((name, 1)));
            }
            if (constantCurvesToAdd.Count > 0)
            {
                var layerMotion = new AnimationClip() {
                    hideFlags = HideFlags.None,
                    name = "SynthosFxOptimizer_MergedLayers_Constants",
                    frameRate = 60,
                    wrapMode = WrapMode.Default
                };
                foreach (var curve in constantCurvesToAdd)
                {
                    AnimationUtility.SetEditorCurve(layerMotion, curve.binding, new AnimationCurve(new Keyframe(0, curve.value)));
                }
                AddToAsset(layerMotion);
                motions.Add(new ChildMotion() {
                    motion = layerMotion,
                    directBlendParameter = mergedLayersParameter,
                    timeScale = 1f
                });
            }
            directBlendTree.children = motions.ToArray();
            AddToAsset(directBlendTree);
            var state = new AnimatorState() {
                name = "SynthosFxOptimizer_MergedLayers",
                writeDefaultValues = true,
                hideFlags = HideFlags.HideInHierarchy,
                motion = directBlendTree
            };
            AddToAsset(state);
            var stateMachine = new AnimatorStateMachine() {
                name = "SynthosFxOptimizer_MergedLayers",
                hideFlags = HideFlags.HideInHierarchy,
                states = new ChildAnimatorState[1] {
                    new() {
                        state = state,
                        position = new Vector3(250, 0, 0)
                    }
                }
            };
            AddToAsset(stateMachine);
            AddLayer(new AnimatorControllerLayer {
                avatarMask = null,
                blendingMode = AnimatorLayerBlendingMode.Override,
                defaultWeight = 1f,
                iKPass = false,
                name = "SynthosFxOptimizer_MergedLayers",
                syncedLayerAffectsTiming = false,
                stateMachine = stateMachine
            }, mergedLayerPosition);
        }

        private AnimatorControllerLayer CloneLayer(AnimatorControllerLayer old, bool isFirstLayer = false)
        {
            var n = new AnimatorControllerLayer
            {
                avatarMask = old.avatarMask,
                blendingMode = old.blendingMode,
                defaultWeight = isFirstLayer ? 1f : old.defaultWeight,
                iKPass = old.iKPass,
                name = old.name,
                syncedLayerAffectsTiming = old.syncedLayerAffectsTiming,
                syncedLayerIndex = isFxLayer && fxLayerMap.TryGetValue(old.syncedLayerIndex, out int newLayerIndex) ? newLayerIndex : old.syncedLayerIndex,
                stateMachine = CloneStateMachine(old.stateMachine, old.name)
            };
            using (new Profiler.Section("AnimatorOptimizer.CloneTransitions"))
                CloneTransitions(old.stateMachine, n.stateMachine);
            return n;
        }

        private void CloneOverrideMotions(AnimatorControllerLayer layer, AnimatorControllerLayer old)
        {
            foreach (var stateMotionPair in old.EnumerateAllMotionOverrides())
            {
                var state = stateMotionPair.state;
                var motion = stateMotionPair.motion;
                if (motion != null && stateMap.TryGetValue(state, out AnimatorState newState))
                {
                    layer.SetOverrideMotion(newState, motion);
                }
            }
        }

        private AnimatorStateMachine CloneStateMachine(AnimatorStateMachine old, string layerName)
        {
            ChildAnimatorStateMachine CloneChildStateMachine(ChildAnimatorStateMachine old)
            {
                var n = new ChildAnimatorStateMachine
                {
                    position = old.position,
                    stateMachine = CloneStateMachine(old.stateMachine, layerName)
                };
                return n;
            }
            ChildAnimatorState CloneChildAnimatorState(ChildAnimatorState old)
            {
                var n = new ChildAnimatorState
                {
                    position = old.position,
                    state = CloneAnimatorState(old.state)
                };
                using var _ = new Profiler.Section("AnimatorOptimizer.CloneBehaviours");
                foreach (var oldb in old.state.behaviours)
                {
                    var behaviour = n.state.AddStateMachineBehaviour(oldb.GetType());
                    if (behaviour == null)
                    {
                        Debug.LogWarning($"Failed to clone state machine behaviour of type '{oldb.GetType()}' in layer '{layerName}' on state '{old.state.name}'");
                        logMessages.Add(($"Warning: Failed to clone state machine behaviour of type '{oldb.GetType().FullName}' in layer '{layerName}' on state '{old.state.name}'", 1));
                        continue;
                    }
                    CloneBehaviourParameters(oldb, behaviour);
                }
                return n;
            }

            var n = new AnimatorStateMachine
            {
                anyStatePosition = old.anyStatePosition,
                entryPosition = old.entryPosition,
                exitPosition = old.exitPosition,
                hideFlags = old.hideFlags,
                name = old.name,
                parentStateMachinePosition = old.parentStateMachinePosition,
                stateMachines = old.stateMachines.Select(x => CloneChildStateMachine(x)).ToArray(),
                states = old.states.Select(x => CloneChildAnimatorState(x)).ToArray()
            };
            DisableUndo(n);
            stateMachineMap[old] = n;
            
            AddToAsset(n);
            n.defaultState = FindMatchingState(old.defaultState);

            using var _ = new Profiler.Section("AnimatorOptimizer.CloneBehaviours");
            foreach (var oldb in old.behaviours)
            {
                var behaviour = n.AddStateMachineBehaviour(oldb.GetType());
                if (behaviour == null)
                {
                    Debug.LogWarning($"Failed to clone state machine behaviour of type '{oldb.GetType()}' in layer '{layerName}' on state machine '{old.name}'");
                    logMessages.Add(($"Warning: Failed to clone state machine behaviour of type '{oldb.GetType().FullName}' in layer '{layerName}' on state machine '{old.name}'", 1));
                    continue;
                }
                CloneBehaviourParameters(oldb, behaviour);
            }
            return n;
        }

        private AnimatorState CloneAnimatorState(AnimatorState old)
        {
            // Checks if the motion is a blend tree, to avoid accidental blend tree sharing between animator assets
            Motion motion = old.motion;
            if (motion is BlendTree oldTree)
            {
                using var _ = new Profiler.Section("AnimatorOptimizer.CloneBlendTree");
                var tree = CloneBlendTree(null, oldTree);
                motion = tree;
                // need to save the blend tree into the animator
                tree.hideFlags = HideFlags.HideInHierarchy;
                AddToAsset(motion);
            }

            var n = new AnimatorState
            {
                cycleOffset = old.cycleOffset,
                cycleOffsetParameter = old.cycleOffsetParameter,
                cycleOffsetParameterActive = old.cycleOffsetParameterActive,
                hideFlags = old.hideFlags,
                iKOnFeet = old.iKOnFeet,
                mirror = old.mirror,
                mirrorParameter = old.mirrorParameter,
                mirrorParameterActive = old.mirrorParameterActive,
                motion = motion,
                name = old.name,
                speed = old.speed,
                speedParameter = old.speedParameter,
                speedParameterActive = old.speedParameterActive,
                tag = old.tag,
                timeParameter = old.timeParameter,
                timeParameterActive = old.timeParameterActive,
                writeDefaultValues = old.writeDefaultValues
            };
            DisableUndo(n);
            if (old.cycleOffsetParameterActive) MarkParameterUsed(old.cycleOffsetParameter);
            if (old.mirrorParameterActive) MarkParameterUsed(old.mirrorParameter);
            if (old.speedParameterActive) MarkParameterUsed(old.speedParameter);
            if (old.timeParameterActive) MarkParameterUsed(old.timeParameter);
            stateMap[old] = n;
            AddToAsset(n);
            return n;
        }

        // Taken from here: https://gist.github.com/phosphoer/93ca8dcbf925fc006e4e9f6b799c13b0
        private BlendTree CloneBlendTree(BlendTree parentTree, BlendTree oldTree)
        {
            // Create a child tree in the destination parent, this seems to be the only way to correctly 
            // add a child tree as opposed to AddChild(motion)
            BlendTree pastedTree = new BlendTree();
            pastedTree.name = oldTree.name;
            pastedTree.blendType = oldTree.blendType;
            pastedTree.blendParameter = oldTree.blendParameter;
            pastedTree.blendParameterY = oldTree.blendParameterY;
            pastedTree.minThreshold = oldTree.minThreshold;
            pastedTree.maxThreshold = oldTree.maxThreshold;
            pastedTree.useAutomaticThresholds = oldTree.useAutomaticThresholds;
            MarkParameterUsed(oldTree.blendParameter);
            if (oldTree.blendType != BlendTreeType.Direct && oldTree.blendType != BlendTreeType.Simple1D)
                MarkParameterUsed(oldTree.blendParameterY);

            // Recursively duplicate the tree structure
            // Motions can be directly added as references while trees must be recursively to avoid accidental sharing
            var source = oldTree.children;
            var children = new ChildMotion[source.Length];
            for(int i = 0; i < children.Length; i++)
            {
                var child = source[i];

                var childMotion = new ChildMotion
                {
                    timeScale = child.timeScale,
                    position = child.position,
                    cycleOffset = child.cycleOffset,
                    mirror = child.mirror,
                    threshold = child.threshold,
                    directBlendParameter = child.directBlendParameter
                };
                if (oldTree.blendType == BlendTreeType.Direct)
                    MarkParameterUsed(child.directBlendParameter);

                if (child.motion is BlendTree tree)
                {
                    var childTree = CloneBlendTree(pastedTree, tree);
                    childMotion.motion = childTree;
                    // need to save the blend tree into the animator
                    childTree.hideFlags = HideFlags.HideInHierarchy;
                    AddToAsset(childTree);
                }
                else
                {
                    childMotion.motion = child.motion;
                }
                
                children[i] = childMotion;
            }
            pastedTree.children = children;

            using (new Profiler.Section("AnimatorOptimizer.CopyNormalizedBlendValues"))
                CopyNormalizedBlendValuesProperty(oldTree, pastedTree);

            return pastedTree;
        }

        public static void CopyNormalizedBlendValuesProperty(BlendTree source, BlendTree target)
        {
            if (source.blendType != BlendTreeType.Direct)
            {
                return;
            }
            using var sourceSO = new SerializedObject(source);
            using var targetSO = new SerializedObject(target);
            // copy the Normalized Blend Values toggle via serialized object since no api exists for it
            var sourceProperty = sourceSO.FindProperty("m_NormalizedBlendValues");
            var targetProperty = targetSO.FindProperty("m_NormalizedBlendValues");
            targetProperty.boolValue = sourceProperty.boolValue;
            targetSO.ApplyModifiedProperties();
        }

        private void CloneBehaviourParameters(StateMachineBehaviour old, StateMachineBehaviour n)
        {
            if (old.GetType() != n.GetType())
            {
                throw new System.ArgumentException("2 state machine behaviours that should be of the same type are not.");
            }
            switch (n)
            {
                case VRCAnimatorLayerControl l:
                {
                    var o = old as VRCAnimatorLayerControl;
                    l.ApplySettings = o.ApplySettings;
                    l.blendDuration = o.blendDuration;
                    l.debugString = o.debugString;
                    l.goalWeight = o.goalWeight;
                    l.layer = o.layer;
                    l.playable = o.playable;
                    if (l.playable == BlendableLayer.FX && fxLayerMap.TryGetValue(o.layer, out int newLayer))
                    {
                        l.layer = newLayer;
                    }
                    break;
                }
                case VRCAnimatorPlayAudio:
                {
                    var o = old as VRCAnimatorPlayAudio;
                    EditorUtility.CopySerialized(old, n);
                    if (o.PlaybackOrder == VRCAnimatorPlayAudio.Order.Parameter)
                        MarkParameterUsed(o.ParameterName);
                    break;
                }
                case VRCAvatarParameterDriver:
                {
                    var o = old as VRCAvatarParameterDriver;
                    EditorUtility.CopySerialized(old, n);
                    foreach (var p in o.parameters)
                    {
                        MarkParameterUsed(p.name);
                        if (p.type == VRCAvatarParameterDriver.ChangeType.Copy)
                            MarkParameterUsed(p.source);
                    }
                    break;
                }
                default:
                {
                    EditorUtility.CopySerialized(old, n);
                    break;
                }
            }
        }

        private List<AnimatorState> GetStatesRecursive(AnimatorStateMachine sm)
        {
            List<AnimatorState> childrenStates = sm.states.Select(x => x.state).ToList();
            foreach (var child in sm.stateMachines.Select(x => x.stateMachine))
                childrenStates.AddRange(GetStatesRecursive(child));

            return childrenStates;
        }

        private List<AnimatorStateMachine> GetStateMachinesRecursive(AnimatorStateMachine sm,
            IDictionary<AnimatorStateMachine, AnimatorStateMachine> newAnimatorsByChildren = null)
        {
            List<AnimatorStateMachine> childrenSm = sm.stateMachines.Select(x => x.stateMachine).ToList();

            List<AnimatorStateMachine> gcsm = new List<AnimatorStateMachine>();
            gcsm.Add(sm);
            foreach (var child in childrenSm)
            {
                newAnimatorsByChildren?.Add(child, sm);
                gcsm.AddRange(GetStateMachinesRecursive(child, newAnimatorsByChildren));
            }
            
            return gcsm;
        }

        private AnimatorState FindMatchingState(AnimatorState original)
        {
            return original == null ? null : stateMap.TryGetValue(original, out AnimatorState state) ? state : null;
        }
        
        private AnimatorStateMachine FindMatchingStateMachine(AnimatorStateMachine original)
        {
            return original == null ? null : stateMachineMap.TryGetValue(original, out AnimatorStateMachine stateMachine) ? stateMachine : null;
        }

        private void CloneTransitions(AnimatorStateMachine old, AnimatorStateMachine n)
        {
            List<AnimatorState> oldStates = GetStatesRecursive(old);
            List<AnimatorState> newStates = GetStatesRecursive(n);
            var newAnimatorsByChildren = new Dictionary<AnimatorStateMachine, AnimatorStateMachine>();
            var oldAnimatorsByChildren = new Dictionary<AnimatorStateMachine, AnimatorStateMachine>();
            List<AnimatorStateMachine> oldStateMachines = GetStateMachinesRecursive(old, oldAnimatorsByChildren);
            List<AnimatorStateMachine> newStateMachines = GetStateMachinesRecursive(n, newAnimatorsByChildren);
            // Generate state transitions. Built directly and set once per state: Unity's AddTransition helpers grow the
            // array and look up the asset path again for every transition, which added up on big controllers.
            var newTransitions = new List<AnimatorStateTransition>();
            for (int i = 0; i < oldStates.Count; i++)
            {
                newTransitions.Clear();
                foreach (var transition in oldStates[i].transitions)
                {
                    var newTransition = CloneStateTransition(transition);
                    if (newTransition != null)
                        newTransitions.Add(newTransition);
                }
                if (newTransitions.Count > 0)
                    newStates[i].transitions = newStates[i].transitions.Concat(newTransitions).ToArray();
            }
            
            for (int i = 0; i < oldStateMachines.Count; i++)
            {
                if(oldAnimatorsByChildren.ContainsKey(oldStateMachines[i]) && newAnimatorsByChildren.ContainsKey(newStateMachines[i]))
                {
                    foreach (var transition in oldAnimatorsByChildren[oldStateMachines[i]].GetStateMachineTransitions(oldStateMachines[i]))
                    {
                        AnimatorTransition newTransition = null;
                        if (transition.isExit && transition.destinationState == null && transition.destinationStateMachine == null)
                        {
                            newTransition = newAnimatorsByChildren[newStateMachines[i]].AddStateMachineExitTransition(newStateMachines[i]);
                        }
                        else if (transition.destinationState != null)
                        {
                            var dstState = FindMatchingState(transition.destinationState);
                            if (dstState != null)
                                newTransition = newAnimatorsByChildren[newStateMachines[i]].AddStateMachineTransition(newStateMachines[i], dstState);
                        }
                        else if (transition.destinationStateMachine != null)
                        {
                            var dstState = FindMatchingStateMachine(transition.destinationStateMachine);
                            if (dstState != null)
                                newTransition = newAnimatorsByChildren[newStateMachines[i]].AddStateMachineTransition(newStateMachines[i], dstState);
                        }

                        if (newTransition != null)
                            ApplyTransitionSettings(transition, newTransition);
                    }
                }
                // Generate AnyState transitions
                GenerateStateMachineBaseTransitions(oldStateMachines[i], newStateMachines[i], oldStates, newStates, oldStateMachines, newStateMachines);
            }
        }

        private void GenerateStateMachineBaseTransitions(AnimatorStateMachine old, AnimatorStateMachine n, List<AnimatorState> oldStates,
            List<AnimatorState> newStates, List<AnimatorStateMachine> oldStateMachines, List<AnimatorStateMachine> newStateMachines)
        {
            var newAnyStateTransitions = new List<AnimatorStateTransition>();
            foreach (var transition in old.anyStateTransitions)
            {
                // an any state transition always has a destination, an exit one gets dropped like before
                if (transition.destinationState == null && transition.destinationStateMachine == null)
                    continue;
                var newTransition = CloneStateTransition(transition);
                if (newTransition != null)
                    newAnyStateTransitions.Add(newTransition);
            }
            if (newAnyStateTransitions.Count > 0)
                n.anyStateTransitions = n.anyStateTransitions.Concat(newAnyStateTransitions).ToArray();

            // Generate EntryState transitions
            foreach (var transition in old.entryTransitions)
            {
                AnimatorTransition newTransition = null;
                if (transition.destinationState != null)
                {
                    var dstState = FindMatchingState(transition.destinationState);
                    if (dstState != null)
                        newTransition = n.AddEntryTransition(dstState);
                }
                else if (transition.destinationStateMachine != null)
                {
                    var dstState = FindMatchingStateMachine(transition.destinationStateMachine);
                    if (dstState != null)
                        newTransition = n.AddEntryTransition(dstState);
                }

                if (newTransition != null)
                    ApplyTransitionSettings(transition, newTransition);
            }
        }

        // A copy of a state or any state transition: what AnimatorState.AddTransition / AddExitTransition and
        // AnimatorStateMachine.AddAnyStateTransition create, with the old transition's settings. The caller adds it to
        // the state. Null when the destination isn't in the copy (skipped like before).
        private AnimatorStateTransition CloneStateTransition(AnimatorStateTransition transition)
        {
            AnimatorState dstState = null;
            AnimatorStateMachine dstStateMachine = null;
            bool isExit = transition.isExit && transition.destinationState == null && transition.destinationStateMachine == null;
            if (!isExit)
            {
                if (transition.destinationState != null)
                    dstState = FindMatchingState(transition.destinationState);
                else if (transition.destinationStateMachine != null)
                    dstStateMachine = FindMatchingStateMachine(transition.destinationStateMachine);
                if (dstState == null && dstStateMachine == null)
                    return null;
            }
            var newTransition = new AnimatorStateTransition();
            DisableUndo(newTransition);
            if (dstState != null)
                newTransition.destinationState = dstState;
            else if (dstStateMachine != null)
                newTransition.destinationStateMachine = dstStateMachine;
            AddToAsset(newTransition);
            ApplyTransitionSettings(transition, newTransition);
            return newTransition;
        }

        // The conditions to give a copied transition, with bools and ints changed to floats where the layer merge needs it.
        // Set as one array: AddCondition grows the array once per condition.
        private readonly List<AnimatorCondition> newConditions = new();
        private AnimatorCondition[] CloneConditions(AnimatorCondition[] conditions) {
            using var _ = new Profiler.Section("AnimatorOptimizer.AddCondition");
            newConditions.Clear();
            void Add(AnimatorConditionMode mode, float threshold, string parameter) =>
                newConditions.Add(new AnimatorCondition { mode = mode, threshold = threshold, parameter = parameter });
            foreach (var condition in conditions) {
                MarkParameterUsed(condition.parameter);
                if (boolsToChangeToFloat.Contains(condition.parameter)) {
                    var mode = condition.mode == AnimatorConditionMode.If ? AnimatorConditionMode.Greater : AnimatorConditionMode.Less;
                    Add(mode, 0.5f, condition.parameter);
                } else if (intsToChangeToFloat.Contains(condition.parameter)) {
                    if (condition.mode == AnimatorConditionMode.Equals) {
                        Add(AnimatorConditionMode.Less, condition.threshold + 0.5f, condition.parameter);
                        Add(AnimatorConditionMode.Greater, condition.threshold - 0.5f, condition.parameter);
                    } else {
                        Add(condition.mode, condition.threshold + (condition.mode == AnimatorConditionMode.Greater ? 0.5f : -0.5f), condition.parameter);
                    }
                } else {
                    Add(condition.mode, condition.threshold, condition.parameter);
                }
            }
            return newConditions.ToArray();
        }

        private void ApplyTransitionSettings(AnimatorStateTransition transition, AnimatorStateTransition newTransition)
        {
            DisableUndo(newTransition);
            newTransition.canTransitionToSelf = transition.canTransitionToSelf;
            newTransition.duration = transition.duration;
            newTransition.exitTime = transition.exitTime;
            newTransition.hasExitTime = transition.hasExitTime;
            newTransition.hasFixedDuration = transition.hasFixedDuration;
            newTransition.hideFlags = transition.hideFlags;
            newTransition.isExit = transition.isExit;
            newTransition.mute = transition.mute;
            newTransition.name = transition.name;
            newTransition.offset = transition.offset;
            newTransition.interruptionSource = transition.interruptionSource;
            newTransition.orderedInterruption = transition.orderedInterruption;
            newTransition.solo = transition.solo;
            newTransition.conditions = CloneConditions(transition.conditions);
        }

        private void ApplyTransitionSettings(AnimatorTransition transition, AnimatorTransition newTransition)
        {
            DisableUndo(newTransition);
            newTransition.hideFlags = transition.hideFlags;
            newTransition.isExit = transition.isExit;
            newTransition.mute = transition.mute;
            newTransition.name = transition.name;
            newTransition.solo = transition.solo;
            newTransition.conditions = CloneConditions(transition.conditions);
        }
    }
}
#endif