using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.Animations;
using UnityEngine;

namespace Mitsuki.AnimTester.Editor
{
    [Flags]
    internal enum ParameterUsageFlags
    {
        None = 0,
        Transition = 1 << 0,
        BlendTree = 1 << 1,
        StateParam = 1 << 2,
        Behaviour = 1 << 3
    }

    internal sealed class TransitionEntry
    {
        public AnimatorTransitionBase transition;
        public AnimatorStateTransition stateTransition;
        public AnimatorState sourceState;
        public AnimatorStateMachine ownerStateMachine;
        public AnimatorStateMachine sourceStateMachine;
        public AnimatorStateMachine destinationStateMachine;
        public string sourceLabel;
        public string destinationLabel;
        public AnimatorState resolvedDestinationState;
        public bool isAnyState;
        public bool isEntry;
        public bool isExit;
        public bool hasExitTime;
        public float exitTime;
        public float duration;
        public bool hasFixedDuration;
        public bool isMuted;
        public bool isSolo;
        public bool canTransitionToSelf;
        public AnimatorCondition[] conditions = Array.Empty<AnimatorCondition>();
    }

    internal sealed class StateEntry
    {
        public AnimatorState state;
        public AnimatorStateMachine ownerStateMachine;
        public Vector2 position;
        public string name;
        public string fullPath;
        public int fullPathHash;
        public int altFullPathHash;
        public int shortNameHash;
        public string subMachinePath;
        public Motion effectiveMotion;
        public StateMachineBehaviour[] behaviours = Array.Empty<StateMachineBehaviour>();
        public readonly List<TransitionEntry> outgoingTransitions = new List<TransitionEntry>();
    }

    internal sealed class LayerParameterInfo
    {
        public string name;
        public bool existsInController;
        public AnimatorControllerParameterType type;
        public float defaultFloat;
        public int defaultInt;
        public bool defaultBool;
        public ParameterUsageFlags usage;
        public readonly List<float> floatThresholds = new List<float>();
        public readonly List<int> intThresholds = new List<int>();
    }

    internal sealed class LayerAnalysisResult
    {
        public int layerIndex;
        public string layerName;
        public float defaultWeight;
        public bool isSyncedLayer;
        public AnimatorStateMachine rootStateMachine;
        public AnimatorState defaultState;
        public readonly List<StateEntry> states = new List<StateEntry>();
        public readonly List<TransitionEntry> anyStateTransitions = new List<TransitionEntry>();
        public readonly List<TransitionEntry> allTransitions = new List<TransitionEntry>();
        public readonly List<LayerParameterInfo> usedParameters = new List<LayerParameterInfo>();
        public readonly Dictionary<int, StateEntry> stateByHash = new Dictionary<int, StateEntry>();
        public readonly Dictionary<AnimatorState, StateEntry> stateByAsset = new Dictionary<AnimatorState, StateEntry>();
        public readonly Dictionary<AnimatorStateMachine, AnimatorStateMachine> parentMachineMap = new Dictionary<AnimatorStateMachine, AnimatorStateMachine>();
        public readonly Dictionary<AnimatorStateMachine, List<StateEntry>> statesByMachine = new Dictionary<AnimatorStateMachine, List<StateEntry>>();
        public readonly Dictionary<AnimatorStateMachine, List<TransitionEntry>> anyTransitionsByMachine = new Dictionary<AnimatorStateMachine, List<TransitionEntry>>();
        public readonly Dictionary<AnimatorStateMachine, List<TransitionEntry>> entryTransitionsByMachine = new Dictionary<AnimatorStateMachine, List<TransitionEntry>>();
        public readonly Dictionary<AnimatorStateMachine, List<TransitionEntry>> smTransitionsBySourceMachine = new Dictionary<AnimatorStateMachine, List<TransitionEntry>>();
        public readonly Dictionary<AnimatorStateMachine, StateMachineBehaviour[]> machineBehaviours = new Dictionary<AnimatorStateMachine, StateMachineBehaviour[]>();

        public bool MachineContainsState(AnimatorStateMachine sm, AnimatorState target)
        {
            if (sm == null || target == null) return false;
            return MachineContainsStateRecursive(sm, target, new HashSet<AnimatorStateMachine>());
        }

        private static bool MachineContainsStateRecursive(
            AnimatorStateMachine sm,
            AnimatorState target,
            HashSet<AnimatorStateMachine> visited)
        {
            if (sm == null || !visited.Add(sm)) return false;
            foreach (var cs in sm.states)
            {
                if (cs.state == target) return true;
            }
            foreach (var csm in sm.stateMachines)
            {
                if (MachineContainsStateRecursive(csm.stateMachine, target, visited)) return true;
            }
            return false;
        }
    }

    internal sealed class SolveResult
    {
        public bool success;
        public string errorMessage;
        public readonly Dictionary<string, float> floatUpdates = new Dictionary<string, float>();
        public readonly Dictionary<string, int> intUpdates = new Dictionary<string, int>();
        public readonly Dictionary<string, bool> boolUpdates = new Dictionary<string, bool>();
        public readonly List<string> triggersToFire = new List<string>();
    }

    internal static class AnimatorLayerAnalyzer
    {
        private sealed class ParamAccumulator
        {
            public ParameterUsageFlags usage;
            public readonly HashSet<float> floatThresholds = new HashSet<float>();
            public readonly HashSet<int> intThresholds = new HashSet<int>();
        }

        public static LayerAnalysisResult Analyze(AnimatorController controller, int layerIndex)
        {
            var result = new LayerAnalysisResult { layerIndex = layerIndex };
            if (controller == null) return result;

            var layers = controller.layers;
            if (layerIndex < 0 || layerIndex >= layers.Length) return result;

            var layer = layers[layerIndex];
            result.layerName = layer.name;
            result.defaultWeight = layerIndex == 0 ? 1f : layer.defaultWeight;
            result.isSyncedLayer = layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < layers.Length;

            AnimatorControllerLayer effectiveLayer = result.isSyncedLayer ? layers[layer.syncedLayerIndex] : layer;
            AnimatorStateMachine rootSm = effectiveLayer.stateMachine;
            if (rootSm == null) return result;

            result.rootStateMachine = rootSm;
            result.defaultState = rootSm.defaultState;

            var paramMap = new Dictionary<string, AnimatorControllerParameter>();
            foreach (var p in controller.parameters)
            {
                if (p != null && !string.IsNullOrEmpty(p.name) && !paramMap.ContainsKey(p.name))
                {
                    paramMap.Add(p.name, p);
                }
            }

            var accumulators = new Dictionary<string, ParamAccumulator>();
            var visitedMachines = new HashSet<AnimatorStateMachine>();
            var visitedBlendTrees = new HashSet<BlendTree>();

            string rootLayerPrefix = string.IsNullOrEmpty(layer.name) ? rootSm.name : layer.name;
            string altRootPrefix = rootSm.name;

            TraverseStateMachine(
                rootSm,
                layer,
                result.isSyncedLayer,
                rootLayerPrefix,
                altRootPrefix,
                string.Empty,
                visitedMachines,
                visitedBlendTrees,
                paramMap,
                accumulators,
                result);

            foreach (var p in controller.parameters)
            {
                if (p == null || string.IsNullOrEmpty(p.name)) continue;
                if (!accumulators.TryGetValue(p.name, out var acc)) continue;

                var info = new LayerParameterInfo
                {
                    name = p.name,
                    existsInController = true,
                    type = p.type,
                    defaultFloat = p.defaultFloat,
                    defaultInt = p.defaultInt,
                    defaultBool = p.defaultBool,
                    usage = acc.usage
                };
                info.floatThresholds.AddRange(acc.floatThresholds.OrderBy(v => v));
                info.intThresholds.AddRange(acc.intThresholds.OrderBy(v => v));
                result.usedParameters.Add(info);
            }

            foreach (var kvp in accumulators)
            {
                if (paramMap.ContainsKey(kvp.Key)) continue;

                var info = new LayerParameterInfo
                {
                    name = kvp.Key,
                    existsInController = false,
                    type = AnimatorControllerParameterType.Float,
                    usage = kvp.Value.usage
                };
                info.floatThresholds.AddRange(kvp.Value.floatThresholds.OrderBy(v => v));
                info.intThresholds.AddRange(kvp.Value.intThresholds.OrderBy(v => v));
                result.usedParameters.Add(info);
            }

            return result;
        }

        private static void TraverseStateMachine(
            AnimatorStateMachine sm,
            AnimatorControllerLayer layer,
            bool isSyncedLayer,
            string fullPrefix,
            string altPrefix,
            string subMachinePath,
            HashSet<AnimatorStateMachine> visitedMachines,
            HashSet<BlendTree> visitedBlendTrees,
            Dictionary<string, AnimatorControllerParameter> paramMap,
            Dictionary<string, ParamAccumulator> accumulators,
            LayerAnalysisResult result)
        {
            if (sm == null || !visitedMachines.Add(sm)) return;

            if (!result.statesByMachine.TryGetValue(sm, out var machineStates))
            {
                machineStates = new List<StateEntry>();
                result.statesByMachine[sm] = machineStates;
            }
            if (!result.anyTransitionsByMachine.TryGetValue(sm, out var machineAny))
            {
                machineAny = new List<TransitionEntry>();
                result.anyTransitionsByMachine[sm] = machineAny;
            }
            if (!result.entryTransitionsByMachine.TryGetValue(sm, out var machineEntry))
            {
                machineEntry = new List<TransitionEntry>();
                result.entryTransitionsByMachine[sm] = machineEntry;
            }
            var smBehaviours = sm.behaviours ?? Array.Empty<StateMachineBehaviour>();
            result.machineBehaviours[sm] = smBehaviours;
            foreach (var smb in smBehaviours)
            {
                foreach (var pName in AnimatorBehaviourSimulator.ExtractReferencedParameters(smb))
                {
                    AddUsage(accumulators, pName, ParameterUsageFlags.Behaviour);
                }
            }

            foreach (var childState in sm.states)
            {
                var state = childState.state;
                if (state == null) continue;

                string fullPath = string.IsNullOrEmpty(fullPrefix) ? state.name : fullPrefix + "." + state.name;
                string altPath = string.IsNullOrEmpty(altPrefix) ? state.name : altPrefix + "." + state.name;
                Motion effectiveMotion = isSyncedLayer ? layer.GetOverrideMotion(state) : state.motion;

                var stateEntry = new StateEntry
                {
                    state = state,
                    ownerStateMachine = sm,
                    position = new Vector2(childState.position.x, childState.position.y),
                    name = state.name,
                    fullPath = fullPath,
                    fullPathHash = Animator.StringToHash(fullPath),
                    altFullPathHash = Animator.StringToHash(altPath),
                    shortNameHash = state.nameHash,
                    subMachinePath = subMachinePath,
                    effectiveMotion = effectiveMotion,
                    behaviours = state.behaviours ?? Array.Empty<StateMachineBehaviour>()
                };

                foreach (var smb in stateEntry.behaviours)
                {
                    foreach (var pName in AnimatorBehaviourSimulator.ExtractReferencedParameters(smb))
                    {
                        AddUsage(accumulators, pName, ParameterUsageFlags.Behaviour);
                    }
                }

                RegisterStateHash(result.stateByHash, stateEntry.fullPathHash, stateEntry);
                RegisterStateHash(result.stateByHash, stateEntry.altFullPathHash, stateEntry);
                if (!result.stateByHash.ContainsKey(stateEntry.shortNameHash))
                {
                    result.stateByHash[stateEntry.shortNameHash] = stateEntry;
                }
                if (!result.stateByAsset.ContainsKey(state))
                {
                    result.stateByAsset[state] = stateEntry;
                }

                RecordStateParameters(state, accumulators);
                RecordMotionParameters(effectiveMotion, visitedBlendTrees, paramMap, accumulators);

                if (state.transitions != null)
                {
                    foreach (var tr in state.transitions)
                    {
                        if (tr == null) continue;
                        var entry = BuildTransitionEntry(tr, tr, sm, state, null, state.name, false, false, result.defaultState);
                        stateEntry.outgoingTransitions.Add(entry);
                        result.allTransitions.Add(entry);
                        RecordConditions(tr.conditions, paramMap, accumulators);
                    }
                }

                result.states.Add(stateEntry);
                machineStates.Add(stateEntry);
            }

            if (sm.anyStateTransitions != null)
            {
                foreach (var tr in sm.anyStateTransitions)
                {
                    if (tr == null) continue;
                    var entry = BuildTransitionEntry(tr, tr, sm, null, null, "Any State", true, false, result.defaultState);
                    result.anyStateTransitions.Add(entry);
                    machineAny.Add(entry);
                    result.allTransitions.Add(entry);
                    RecordConditions(tr.conditions, paramMap, accumulators);
                }
            }

            if (sm.entryTransitions != null)
            {
                foreach (var tr in sm.entryTransitions)
                {
                    if (tr == null) continue;
                    var entry = BuildTransitionEntry(tr, null, sm, null, null, "Entry", false, true, result.defaultState);
                    machineEntry.Add(entry);
                    result.allTransitions.Add(entry);
                    RecordConditions(tr.conditions, paramMap, accumulators);
                }
            }

            foreach (var childSm in sm.stateMachines)
            {
                var subSm = childSm.stateMachine;
                if (subSm == null) continue;

                result.parentMachineMap[subSm] = sm;
                if (!result.smTransitionsBySourceMachine.TryGetValue(subSm, out var subSmOutList))
                {
                    subSmOutList = new List<TransitionEntry>();
                    result.smTransitionsBySourceMachine[subSm] = subSmOutList;
                }

                var smTransitions = sm.GetStateMachineTransitions(subSm);
                if (smTransitions != null)
                {
                    foreach (var tr in smTransitions)
                    {
                        if (tr == null) continue;
                        var entry = BuildTransitionEntry(tr, null, sm, null, subSm, subSm.name + " (SM)", false, false, result.defaultState);
                        subSmOutList.Add(entry);
                        result.allTransitions.Add(entry);
                        RecordConditions(tr.conditions, paramMap, accumulators);
                    }
                }

                string nextFull = string.IsNullOrEmpty(fullPrefix) ? subSm.name : fullPrefix + "." + subSm.name;
                string nextAlt = string.IsNullOrEmpty(altPrefix) ? subSm.name : altPrefix + "." + subSm.name;
                string nextSubPath = string.IsNullOrEmpty(subMachinePath) ? subSm.name : subMachinePath + "/" + subSm.name;

                TraverseStateMachine(
                    subSm,
                    layer,
                    isSyncedLayer,
                    nextFull,
                    nextAlt,
                    nextSubPath,
                    visitedMachines,
                    visitedBlendTrees,
                    paramMap,
                    accumulators,
                    result);
            }
        }

        private static void RegisterStateHash(Dictionary<int, StateEntry> dict, int hash, StateEntry entry)
        {
            if (hash != 0 && !dict.ContainsKey(hash))
            {
                dict[hash] = entry;
            }
        }

        private static TransitionEntry BuildTransitionEntry(
            AnimatorTransitionBase tr,
            AnimatorStateTransition stateTr,
            AnimatorStateMachine ownerSm,
            AnimatorState sourceState,
            AnimatorStateMachine sourceSm,
            string sourceLabel,
            bool isAnyState,
            bool isEntry,
            AnimatorState rootDefaultState)
        {
            AnimatorState resolvedDest = tr.destinationState;
            string destLabel;
            if (tr.isExit)
            {
                destLabel = rootDefaultState != null ? "(Exit -> " + rootDefaultState.name + ")" : "(Exit)";
                resolvedDest = rootDefaultState;
            }
            else if (tr.destinationState != null)
            {
                destLabel = tr.destinationState.name;
            }
            else if (tr.destinationStateMachine != null)
            {
                resolvedDest = ResolveDefaultState(tr.destinationStateMachine, new HashSet<AnimatorStateMachine>());
                destLabel = tr.destinationStateMachine.name + (resolvedDest != null ? " (" + resolvedDest.name + ")" : " (SM)");
            }
            else
            {
                destLabel = "(None)";
            }

            return new TransitionEntry
            {
                transition = tr,
                stateTransition = stateTr,
                ownerStateMachine = ownerSm,
                sourceState = sourceState,
                sourceStateMachine = sourceSm,
                destinationStateMachine = tr.destinationStateMachine,
                sourceLabel = sourceLabel,
                destinationLabel = destLabel,
                resolvedDestinationState = resolvedDest,
                isAnyState = isAnyState,
                isEntry = isEntry,
                isExit = tr.isExit,
                hasExitTime = stateTr != null && stateTr.hasExitTime,
                exitTime = stateTr != null ? stateTr.exitTime : 0f,
                duration = stateTr != null ? stateTr.duration : 0.25f,
                hasFixedDuration = stateTr == null || stateTr.hasFixedDuration,
                isMuted = tr.mute,
                isSolo = tr.solo,
                canTransitionToSelf = stateTr != null && stateTr.canTransitionToSelf,
                conditions = tr.conditions ?? Array.Empty<AnimatorCondition>()
            };
        }

        private static AnimatorState ResolveDefaultState(AnimatorStateMachine sm, HashSet<AnimatorStateMachine> visited)
        {
            if (sm == null || !visited.Add(sm)) return null;
            if (sm.defaultState != null) return sm.defaultState;
            foreach (var child in sm.stateMachines)
            {
                var found = ResolveDefaultState(child.stateMachine, visited);
                if (found != null) return found;
            }
            return null;
        }

        private static void RecordStateParameters(AnimatorState state, Dictionary<string, ParamAccumulator> accumulators)
        {
            if (state.speedParameterActive) AddUsage(accumulators, state.speedParameter, ParameterUsageFlags.StateParam);
            if (state.mirrorParameterActive) AddUsage(accumulators, state.mirrorParameter, ParameterUsageFlags.StateParam);
            if (state.cycleOffsetParameterActive) AddUsage(accumulators, state.cycleOffsetParameter, ParameterUsageFlags.StateParam);
            if (state.timeParameterActive) AddUsage(accumulators, state.timeParameter, ParameterUsageFlags.StateParam);
        }

        private static void RecordMotionParameters(
            Motion motion,
            HashSet<BlendTree> visitedBlendTrees,
            Dictionary<string, AnimatorControllerParameter> paramMap,
            Dictionary<string, ParamAccumulator> accumulators)
        {
            var tree = motion as BlendTree;
            if (tree == null || !visitedBlendTrees.Add(tree)) return;

            var children = tree.children;
            switch (tree.blendType)
            {
                case BlendTreeType.Simple1D:
                    AddUsage(accumulators, tree.blendParameter, ParameterUsageFlags.BlendTree);
                    if (children != null)
                    {
                        foreach (var c in children)
                        {
                            RecordNumericThreshold(accumulators, paramMap, tree.blendParameter, c.threshold);
                        }
                    }
                    break;

                case BlendTreeType.SimpleDirectional2D:
                case BlendTreeType.FreeformDirectional2D:
                case BlendTreeType.FreeformCartesian2D:
                    AddUsage(accumulators, tree.blendParameter, ParameterUsageFlags.BlendTree);
                    AddUsage(accumulators, tree.blendParameterY, ParameterUsageFlags.BlendTree);
                    if (children != null)
                    {
                        foreach (var c in children)
                        {
                            RecordNumericThreshold(accumulators, paramMap, tree.blendParameter, c.position.x);
                            RecordNumericThreshold(accumulators, paramMap, tree.blendParameterY, c.position.y);
                        }
                    }
                    break;

                case BlendTreeType.Direct:
                    if (children != null)
                    {
                        foreach (var c in children)
                        {
                            AddUsage(accumulators, c.directBlendParameter, ParameterUsageFlags.BlendTree);
                        }
                    }
                    break;
            }

            if (children != null)
            {
                foreach (var c in children)
                {
                    if (c.motion != null)
                    {
                        RecordMotionParameters(c.motion, visitedBlendTrees, paramMap, accumulators);
                    }
                }
            }
        }

        private static void RecordConditions(
            AnimatorCondition[] conditions,
            Dictionary<string, AnimatorControllerParameter> paramMap,
            Dictionary<string, ParamAccumulator> accumulators)
        {
            if (conditions == null) return;
            foreach (var cond in conditions)
            {
                if (string.IsNullOrEmpty(cond.parameter)) continue;
                AddUsage(accumulators, cond.parameter, ParameterUsageFlags.Transition);
                RecordNumericThreshold(accumulators, paramMap, cond.parameter, cond.threshold);
            }
        }

        private static void RecordNumericThreshold(
            Dictionary<string, ParamAccumulator> accumulators,
            Dictionary<string, AnimatorControllerParameter> paramMap,
            string paramName,
            float threshold)
        {
            if (string.IsNullOrEmpty(paramName)) return;
            if (!accumulators.TryGetValue(paramName, out var acc)) return;

            if (paramMap.TryGetValue(paramName, out var def))
            {
                if (def.type == AnimatorControllerParameterType.Float)
                {
                    acc.floatThresholds.Add(threshold);
                }
                else if (def.type == AnimatorControllerParameterType.Int)
                {
                    acc.intThresholds.Add(Mathf.RoundToInt(threshold));
                }
            }
            else
            {
                acc.floatThresholds.Add(threshold);
            }
        }

        private static void AddUsage(Dictionary<string, ParamAccumulator> accumulators, string paramName, ParameterUsageFlags flag)
        {
            if (string.IsNullOrEmpty(paramName)) return;
            if (!accumulators.TryGetValue(paramName, out var acc))
            {
                acc = new ParamAccumulator();
                accumulators[paramName] = acc;
            }
            acc.usage |= flag;
        }

        public static StateEntry FindStateByStateInfo(LayerAnalysisResult analysis, AnimatorStateInfo stateInfo)
        {
            if (analysis == null) return null;

            foreach (var s in analysis.states)
            {
                if (s.fullPathHash == stateInfo.fullPathHash || s.altFullPathHash == stateInfo.fullPathHash)
                    return s;
            }

            foreach (var s in analysis.states)
            {
                if (s.shortNameHash == stateInfo.shortNameHash)
                    return s;
            }

            if (analysis.stateByHash.TryGetValue(stateInfo.fullPathHash, out var found))
                return found;

            return null;
        }

        public static bool EvaluateCondition(
            AnimatorCondition cond,
            AnimatorControllerParameterType type,
            float floatVal,
            int intVal,
            bool boolVal)
        {
            switch (type)
            {
                case AnimatorControllerParameterType.Bool:
                    return cond.mode == AnimatorConditionMode.If ? boolVal : !boolVal;

                case AnimatorControllerParameterType.Trigger:
                    return boolVal;

                case AnimatorControllerParameterType.Float:
                    if (cond.mode == AnimatorConditionMode.Greater) return floatVal > cond.threshold;
                    if (cond.mode == AnimatorConditionMode.Less) return floatVal < cond.threshold;
                    return false;

                case AnimatorControllerParameterType.Int:
                    int target = Mathf.RoundToInt(cond.threshold);
                    switch (cond.mode)
                    {
                        case AnimatorConditionMode.Equals: return intVal == target;
                        case AnimatorConditionMode.NotEqual: return intVal != target;
                        case AnimatorConditionMode.Greater: return intVal > target;
                        case AnimatorConditionMode.Less: return intVal < target;
                        default: return false;
                    }

                default:
                    return false;
            }
        }

        public static string FormatCondition(AnimatorCondition cond, AnimatorControllerParameterType? type)
        {
            if (type == AnimatorControllerParameterType.Bool)
            {
                return cond.mode == AnimatorConditionMode.If
                    ? cond.parameter + " == true"
                    : cond.parameter + " == false";
            }

            if (type == AnimatorControllerParameterType.Trigger)
            {
                return "Trigger: " + cond.parameter;
            }

            string op;
            switch (cond.mode)
            {
                case AnimatorConditionMode.Equals: op = "=="; break;
                case AnimatorConditionMode.NotEqual: op = "!="; break;
                case AnimatorConditionMode.Greater: op = ">"; break;
                case AnimatorConditionMode.Less: op = "<"; break;
                case AnimatorConditionMode.If: op = "== true"; break;
                case AnimatorConditionMode.IfNot: op = "== false"; break;
                default: op = cond.mode.ToString(); break;
            }

            if (cond.mode == AnimatorConditionMode.If || cond.mode == AnimatorConditionMode.IfNot)
                return cond.parameter + " " + op;

            string valStr = type == AnimatorControllerParameterType.Int
                ? Mathf.RoundToInt(cond.threshold).ToString()
                : cond.threshold.ToString("0.###");
            return cond.parameter + " " + op + " " + valStr;
        }
    }

    internal static class ConditionSolver
    {
        public static SolveResult Solve(
            AnimatorCondition[] conditions,
            Dictionary<string, AnimatorControllerParameter> paramMap,
            Func<string, float> getFloat,
            Func<string, int> getInt,
            Func<string, bool> getBool)
        {
            var result = new SolveResult { success = true };
            if (conditions == null || conditions.Length == 0) return result;

            var grouped = new Dictionary<string, List<AnimatorCondition>>();
            foreach (var cond in conditions)
            {
                if (string.IsNullOrEmpty(cond.parameter)) continue;
                if (!grouped.TryGetValue(cond.parameter, out var list))
                {
                    list = new List<AnimatorCondition>();
                    grouped[cond.parameter] = list;
                }
                list.Add(cond);
            }

            foreach (var kvp in grouped)
            {
                string paramName = kvp.Key;
                List<AnimatorCondition> list = kvp.Value;

                if (!paramMap.TryGetValue(paramName, out var paramDef))
                {
                    result.success = false;
                    result.errorMessage = "パラメーター '" + paramName + "' が Controller に存在しません。";
                    return result;
                }

                switch (paramDef.type)
                {
                    case AnimatorControllerParameterType.Bool:
                        if (!SolveBool(paramName, list, result)) return result;
                        break;

                    case AnimatorControllerParameterType.Trigger:
                        result.triggersToFire.Add(paramName);
                        break;

                    case AnimatorControllerParameterType.Int:
                        if (!SolveInt(paramName, list, getInt(paramName), result)) return result;
                        break;

                    case AnimatorControllerParameterType.Float:
                        if (!SolveFloat(paramName, list, getFloat(paramName), result)) return result;
                        break;
                }
            }

            return result;
        }

        private static bool SolveBool(string paramName, List<AnimatorCondition> list, SolveResult result)
        {
            bool reqTrue = false;
            bool reqFalse = false;
            foreach (var c in list)
            {
                if (c.mode == AnimatorConditionMode.If) reqTrue = true;
                else if (c.mode == AnimatorConditionMode.IfNot) reqFalse = true;
            }

            if (reqTrue && reqFalse)
            {
                result.success = false;
                result.errorMessage = "Bool パラメーター '" + paramName + "' の条件 (true / false) が矛盾しています。";
                return false;
            }

            if (reqTrue) result.boolUpdates[paramName] = true;
            else if (reqFalse) result.boolUpdates[paramName] = false;
            return true;
        }

        private static bool SolveInt(string paramName, List<AnimatorCondition> list, int currentVal, SolveResult result)
        {
            int? equalsVal = null;
            var notEquals = new HashSet<int>();
            int? minExclusive = null;
            int? maxExclusive = null;

            foreach (var c in list)
            {
                int th = Mathf.RoundToInt(c.threshold);
                switch (c.mode)
                {
                    case AnimatorConditionMode.Equals:
                        if (equalsVal.HasValue && equalsVal.Value != th)
                        {
                            result.success = false;
                            result.errorMessage = "Int パラメーター '" + paramName + "' の Equals 条件が矛盾しています (" + equalsVal.Value + " vs " + th + ")。";
                            return false;
                        }
                        equalsVal = th;
                        break;

                    case AnimatorConditionMode.NotEqual:
                        notEquals.Add(th);
                        break;

                    case AnimatorConditionMode.Greater:
                        if (!minExclusive.HasValue || th > minExclusive.Value) minExclusive = th;
                        break;

                    case AnimatorConditionMode.Less:
                        if (!maxExclusive.HasValue || th < maxExclusive.Value) maxExclusive = th;
                        break;
                }
            }

            bool IsValidInt(int v)
            {
                if (notEquals.Contains(v)) return false;
                if (minExclusive.HasValue && v <= minExclusive.Value) return false;
                if (maxExclusive.HasValue && v >= maxExclusive.Value) return false;
                return true;
            }

            if (equalsVal.HasValue)
            {
                if (!IsValidInt(equalsVal.Value))
                {
                    result.success = false;
                    result.errorMessage = "Int パラメーター '" + paramName + "' の条件が矛盾しています (==" + equalsVal.Value + ")。";
                    return false;
                }
                result.intUpdates[paramName] = equalsVal.Value;
                return true;
            }

            if (IsValidInt(currentVal))
            {
                result.intUpdates[paramName] = currentVal;
                return true;
            }

            if (minExclusive.HasValue && maxExclusive.HasValue)
            {
                for (int v = minExclusive.Value + 1; v < maxExclusive.Value; v++)
                {
                    if (IsValidInt(v))
                    {
                        result.intUpdates[paramName] = v;
                        return true;
                    }
                }
                result.success = false;
                result.errorMessage = "Int パラメーター '" + paramName + "' の範囲条件を満たす整数が存在しません。";
                return false;
            }

            if (minExclusive.HasValue)
            {
                int v = minExclusive.Value + 1;
                while (notEquals.Contains(v)) v++;
                result.intUpdates[paramName] = v;
                return true;
            }

            if (maxExclusive.HasValue)
            {
                int v = maxExclusive.Value - 1;
                while (notEquals.Contains(v)) v--;
                result.intUpdates[paramName] = v;
                return true;
            }

            int candidate = 0;
            while (notEquals.Contains(candidate)) candidate++;
            result.intUpdates[paramName] = candidate;
            return true;
        }

        private static bool SolveFloat(string paramName, List<AnimatorCondition> list, float currentVal, SolveResult result)
        {
            float? minExclusive = null;
            float? maxExclusive = null;

            foreach (var c in list)
            {
                if (c.mode == AnimatorConditionMode.Greater)
                {
                    if (!minExclusive.HasValue || c.threshold > minExclusive.Value) minExclusive = c.threshold;
                }
                else if (c.mode == AnimatorConditionMode.Less)
                {
                    if (!maxExclusive.HasValue || c.threshold < maxExclusive.Value) maxExclusive = c.threshold;
                }
            }

            if (minExclusive.HasValue && maxExclusive.HasValue)
            {
                if (minExclusive.Value >= maxExclusive.Value)
                {
                    result.success = false;
                    result.errorMessage = "Float パラメーター '" + paramName + "' の範囲条件が矛盾しています (> " + minExclusive.Value + " かつ < " + maxExclusive.Value + ")。";
                    return false;
                }
                if (currentVal > minExclusive.Value && currentVal < maxExclusive.Value)
                {
                    result.floatUpdates[paramName] = currentVal;
                }
                else
                {
                    result.floatUpdates[paramName] = (minExclusive.Value + maxExclusive.Value) * 0.5f;
                }
                return true;
            }

            if (minExclusive.HasValue)
            {
                if (currentVal > minExclusive.Value)
                {
                    result.floatUpdates[paramName] = currentVal;
                }
                else
                {
                    float step = Mathf.Abs(minExclusive.Value) >= 10f ? 1f : 0.1f;
                    result.floatUpdates[paramName] = minExclusive.Value + step;
                }
                return true;
            }

            if (maxExclusive.HasValue)
            {
                if (currentVal < maxExclusive.Value)
                {
                    result.floatUpdates[paramName] = currentVal;
                }
                else
                {
                    float step = Mathf.Abs(maxExclusive.Value) >= 10f ? 1f : 0.1f;
                    result.floatUpdates[paramName] = maxExclusive.Value - step;
                }
                return true;
            }

            return true;
        }
    }
}
