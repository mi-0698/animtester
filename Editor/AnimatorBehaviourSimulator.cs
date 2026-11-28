using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor.Animations;
using UnityEngine;

namespace Mitsuki.AnimTester.Editor
{
    internal sealed class BehaviourLogEntry
    {
        public string timestamp;
        public int layerIndex;
        public string stateName;
        public string behaviourType;
        public string detail;
        public bool isError;
    }

    internal sealed class LayerWeightBlend
    {
        public int layerIndex;
        public float startWeight;
        public float goalWeight;
        public float duration;
        public float elapsed;
    }

    internal sealed class PendingPoseSpace
    {
        public bool enterPoseSpace;
        public bool fixedDelay;
        public float delayTime;
        public float elapsed;
        public int layerIndex;
        public int stateHash;
    }

    internal interface IBehaviourHost
    {
        Animator ActiveAnimator { get; }
        AnimatorController Controller { get; }
        float ElapsedPreviewTime { get; }
        float GetFloat(string name);
        int GetInteger(string name);
        bool GetBool(string name);
        void SetFloatDirect(string name, float value);
        void SetIntegerDirect(string name, int value);
        void SetBoolDirect(string name, bool value);
        void SetTriggerDirect(string name);
        float GetEffectiveLayerWeight(int layerIndex);
        void SetLayerWeightDirect(int layerIndex, float weight);
        AnimatorStateInfo GetCurrentStateInfo(int layerIndex);
    }

    internal sealed class AnimatorBehaviourSimulator
    {
        private const int MaxLogEntries = 40;

        public readonly List<BehaviourLogEntry> Logs = new List<BehaviourLogEntry>();
        public readonly Dictionary<int, LayerWeightBlend> ActiveLayerBlends = new Dictionary<int, LayerWeightBlend>();
        public readonly Dictionary<string, string> TrackingStates = new Dictionary<string, string>();
        public readonly Dictionary<string, float> PlayableLayerWeights = new Dictionary<string, float>();
        public readonly List<PendingPoseSpace> PendingPoseSpaces = new List<PendingPoseSpace>();
        public bool? LocomotionDisabled { get; private set; }
        public bool? TempPoseSpaceEntered { get; private set; }

        private readonly Dictionary<string, int> _lastRandomInts = new Dictionary<string, int>();

        private static readonly string[] TrackingFieldNames =
        {
            "trackingHead",
            "trackingLeftHand",
            "trackingRightHand",
            "trackingHip",
            "trackingLeftFoot",
            "trackingRightFoot",
            "trackingLeftFingers",
            "trackingRightFingers",
            "trackingEyes",
            "trackingMouth"
        };

        private static readonly string[] TrackingDisplayNames =
        {
            "Head",
            "LeftHand",
            "RightHand",
            "Hip",
            "LeftFoot",
            "RightFoot",
            "LeftFingers",
            "RightFingers",
            "Eyes",
            "Mouth"
        };

        public bool HasSimulatedVrcState =>
            TrackingStates.Count > 0 ||
            LocomotionDisabled.HasValue ||
            TempPoseSpaceEntered.HasValue ||
            PlayableLayerWeights.Count > 0 ||
            ActiveLayerBlends.Count > 0;

        public void Reset()
        {
            Logs.Clear();
            ActiveLayerBlends.Clear();
            TrackingStates.Clear();
            PlayableLayerWeights.Clear();
            PendingPoseSpaces.Clear();
            _lastRandomInts.Clear();
            LocomotionDisabled = null;
            TempPoseSpaceEntered = null;
        }

        public void ClearLogs()
        {
            Logs.Clear();
        }

        public static bool IsVrcBehaviour(StateMachineBehaviour smb)
        {
            return ClassifyBehaviour(smb) != BehaviourKind.Custom;
        }

        public static List<string> ExtractReferencedParameters(StateMachineBehaviour smb)
        {
            var result = new List<string>();
            if (smb == null) return result;
            if (ClassifyBehaviour(smb) != BehaviourKind.ParameterDriver) return result;

            var parametersObj = GetFieldValue<object>(smb, "parameters");
            if (parametersObj is IEnumerable list)
            {
                foreach (var item in list)
                {
                    if (item == null) continue;
                    string dest = GetFieldValue<string>(item, "name");
                    if (!string.IsNullOrEmpty(dest)) result.Add(dest);
                    string src = GetFieldValue<string>(item, "source");
                    if (!string.IsNullOrEmpty(src)) result.Add(src);
                }
            }
            return result;
        }

        public static List<string> DescribeBehaviour(StateMachineBehaviour smb)
        {
            var lines = new List<string>();
            if (smb == null)
            {
                lines.Add("(Missing Behaviour)");
                return lines;
            }

            switch (ClassifyBehaviour(smb))
            {
                case BehaviourKind.ParameterDriver:
                    DescribeParameterDriver(smb, lines);
                    break;

                case BehaviourKind.AnimatorLayerControl:
                    int layer = GetFieldValue<int>(smb, "layer");
                    float goalW = GetFieldValue<float>(smb, "goalWeight");
                    float dur = GetFieldValue<float>(smb, "blendDuration");
                    object playableObj = GetFieldValue<object>(smb, "playable");
                    string pLabel = playableObj != null ? "[" + playableObj + "] " : string.Empty;
                    lines.Add(pLabel + "Layer #" + layer + " → Weight " + goalW.ToString("0.##") + " (" + dur.ToString("0.##") + "s)");
                    break;

                case BehaviourKind.PlayableLayerControl:
                    object pLayer = GetFieldValue<object>(smb, "layer");
                    float pGoal = GetFieldValue<float>(smb, "goalWeight");
                    float pDur = GetFieldValue<float>(smb, "blendDuration");
                    lines.Add("Playable [" + (pLayer ?? "?") + "] → Weight " + pGoal.ToString("0.##") + " (" + pDur.ToString("0.##") + "s)");
                    break;

                case BehaviourKind.TrackingControl:
                    var parts = new List<string>();
                    for (int i = 0; i < TrackingFieldNames.Length; i++)
                    {
                        object v = GetFieldValue<object>(smb, TrackingFieldNames[i]);
                        if (v != null && !string.Equals(v.ToString(), "NoChange", StringComparison.Ordinal))
                        {
                            parts.Add(TrackingDisplayNames[i] + ": " + v);
                        }
                    }
                    lines.Add(parts.Count > 0 ? string.Join(", ", parts) : "(全て NoChange)");
                    break;

                case BehaviourKind.LocomotionControl:
                    bool disable = GetFieldValue<bool>(smb, "disableLocomotion");
                    lines.Add("Locomotion: " + (disable ? "Disable" : "Enable"));
                    break;

                case BehaviourKind.TemporaryPoseSpace:
                    bool enter = GetFieldValue<bool>(smb, "enterPoseSpace");
                    bool fixedDelay = GetFieldValue<bool>(smb, "fixedDelay");
                    float delayTime = GetFieldValue<float>(smb, "delayTime");
                    lines.Add("PoseSpace: " + (enter ? "Enter" : "Exit") + " (Delay: " + delayTime.ToString("0.##") + (fixedDelay ? "s)" : "%)"));
                    break;

                case BehaviourKind.PlayAudio:
                    string sourcePath = GetFieldValue<string>(smb, "SourcePath");
                    bool playEnter = GetFieldValue<bool>(smb, "PlayOnEnter");
                    bool playExit = GetFieldValue<bool>(smb, "PlayOnExit");
                    lines.Add("Audio: " + (string.IsNullOrEmpty(sourcePath) ? "(Root)" : sourcePath) +
                              " [Enter:" + (playEnter ? "ON" : "OFF") + " Exit:" + (playExit ? "ON" : "OFF") + "]");
                    break;

                default:
                    lines.Add("(カスタム StateMachineBehaviour)");
                    break;
            }

            string dbg = GetFieldValue<string>(smb, "debugString");
            if (!string.IsNullOrEmpty(dbg))
            {
                lines.Add("Debug: " + dbg);
            }

            return lines;
        }

        private static void DescribeParameterDriver(StateMachineBehaviour smb, List<string> lines)
        {
            bool localOnly = GetFieldValue<bool>(smb, "localOnly");
            var listObj = GetFieldValue<object>(smb, "parameters");
            if (listObj is IEnumerable list)
            {
                foreach (var item in list)
                {
                    if (item == null) continue;
                    string changeType = GetFieldValue<object>(item, "type")?.ToString() ?? "Set";
                    string name = GetFieldValue<string>(item, "name") ?? "";
                    string source = GetFieldValue<string>(item, "source") ?? "";
                    float value = GetFieldValue<float>(item, "value");
                    float minV = GetFieldValue<float>(item, "valueMin");
                    float maxV = GetFieldValue<float>(item, "valueMax");
                    float chance = GetFieldValue<float>(item, "chance");

                    if (changeType == "Set")
                    {
                        lines.Add("Set " + name + " = " + value.ToString("0.###"));
                    }
                    else if (changeType == "Add")
                    {
                        lines.Add("Add " + name + " += " + value.ToString("0.###"));
                    }
                    else if (changeType == "Random")
                    {
                        lines.Add("Random " + name + " [" + minV.ToString("0.##") + ".." + maxV.ToString("0.##") + ", p=" + chance.ToString("0.##") + "]");
                    }
                    else if (changeType == "Copy")
                    {
                        bool conv = GetFieldValue<bool>(item, "convertRange");
                        lines.Add("Copy " + source + " → " + name + (conv ? " (Range)" : ""));
                    }
                    else
                    {
                        lines.Add(changeType + " " + name);
                    }
                }
            }
            if (lines.Count == 0) lines.Add("(パラメーター変更なし)");
            if (localOnly) lines.Add("[Local Only]");
        }

        public bool ExecuteStateEnter(
            StateMachineBehaviour[] behaviours,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            bool invokeCustom)
        {
            if (behaviours == null || behaviours.Length == 0 || host == null) return false;
            bool anyMutated = false;
            foreach (var smb in behaviours)
            {
                if (smb == null) continue;
                ExecuteSingleBehaviour(smb, host, layerIndex, stateName, invokeCustom, out bool mutated);
                if (mutated) anyMutated = true;
            }
            return anyMutated;
        }

        public void ExecuteStateExit(
            StateMachineBehaviour[] behaviours,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            bool invokeCustom)
        {
            if (!invokeCustom || behaviours == null || behaviours.Length == 0 || host == null || host.ActiveAnimator == null)
                return;

            var stateInfo = host.GetCurrentStateInfo(layerIndex);
            foreach (var smb in behaviours)
            {
                if (smb == null || IsVrcBehaviour(smb)) continue;
                try
                {
                    smb.OnStateExit(host.ActiveAnimator, stateInfo, layerIndex);
                    AddLog(host.ElapsedPreviewTime, layerIndex, stateName, smb.GetType().Name, "OnStateExit() 実行", false);
                }
                catch (Exception ex)
                {
                    AddLog(host.ElapsedPreviewTime, layerIndex, stateName, smb.GetType().Name, "OnStateExit 例外: " + ex.Message, true);
                }
            }
        }

        public void ExecuteStateUpdate(
            StateMachineBehaviour[] behaviours,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            bool invokeCustom)
        {
            if (!invokeCustom || behaviours == null || behaviours.Length == 0 || host == null || host.ActiveAnimator == null)
                return;

            var stateInfo = host.GetCurrentStateInfo(layerIndex);
            foreach (var smb in behaviours)
            {
                if (smb == null || IsVrcBehaviour(smb)) continue;
                try
                {
                    smb.OnStateUpdate(host.ActiveAnimator, stateInfo, layerIndex);
                }
                catch (Exception ex)
                {
                    AddLog(host.ElapsedPreviewTime, layerIndex, stateName, smb.GetType().Name, "OnStateUpdate 例外: " + ex.Message, true);
                }
            }
        }

        public void ExecuteSingleBehaviour(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            bool invokeCustom,
            out bool mutatedParameters)
        {
            mutatedParameters = false;
            if (smb == null || host == null) return;

            string typeName = smb.GetType().Name;
            switch (ClassifyBehaviour(smb))
            {
                case BehaviourKind.ParameterDriver:
                    mutatedParameters = ExecuteParameterDriver(smb, host, layerIndex, stateName, typeName);
                    break;

                case BehaviourKind.AnimatorLayerControl:
                    ExecuteLayerControl(smb, host, layerIndex, stateName, typeName);
                    break;

                case BehaviourKind.PlayableLayerControl:
                    ExecutePlayableLayerControl(smb, host, layerIndex, stateName, typeName);
                    break;

                case BehaviourKind.TrackingControl:
                    ExecuteTrackingControl(smb, host, layerIndex, stateName, typeName);
                    break;

                case BehaviourKind.LocomotionControl:
                    ExecuteLocomotionControl(smb, host, layerIndex, stateName, typeName);
                    break;

                case BehaviourKind.TemporaryPoseSpace:
                    ExecuteTemporaryPoseSpace(smb, host, layerIndex, stateName, typeName);
                    break;

                case BehaviourKind.PlayAudio:
                    string sourcePath = GetFieldValue<string>(smb, "SourcePath");
                    AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName,
                        "PlayAudio (" + (string.IsNullOrEmpty(sourcePath) ? "Root" : sourcePath) + ")", false);
                    break;

                default:
                    if (invokeCustom && host.ActiveAnimator != null)
                    {
                        try
                        {
                            smb.OnStateEnter(host.ActiveAnimator, host.GetCurrentStateInfo(layerIndex), layerIndex);
                            AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName, "OnStateEnter() 実行", false);
                        }
                        catch (Exception ex)
                        {
                            AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName, "OnStateEnter 例外: " + ex.Message, true);
                        }
                    }
                    else
                    {
                        AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName, "カスタムSMB (「カスタムSMB」ONで実行)", false);
                    }
                    break;
            }
        }

        public void Tick(float deltaTime, IBehaviourHost host)
        {
            if (deltaTime <= 0f || host == null) return;

            if (ActiveLayerBlends.Count > 0)
            {
                var finished = new List<int>();
                foreach (var kvp in ActiveLayerBlends)
                {
                    var blend = kvp.Value;
                    blend.elapsed += deltaTime;
                    float t = blend.duration > 0.0001f ? Mathf.Clamp01(blend.elapsed / blend.duration) : 1f;
                    float w = Mathf.Lerp(blend.startWeight, blend.goalWeight, t);
                    host.SetLayerWeightDirect(blend.layerIndex, w);
                    if (t >= 1f)
                    {
                        finished.Add(kvp.Key);
                    }
                }
                foreach (int id in finished)
                {
                    ActiveLayerBlends.Remove(id);
                }
            }

            if (PendingPoseSpaces.Count > 0)
            {
                for (int i = PendingPoseSpaces.Count - 1; i >= 0; i--)
                {
                    var p = PendingPoseSpaces[i];
                    p.elapsed += deltaTime;
                    var cur = host.GetCurrentStateInfo(p.layerIndex);
                    if (cur.fullPathHash != p.stateHash)
                    {
                        PendingPoseSpaces.RemoveAt(i);
                        continue;
                    }
                    bool ready = p.fixedDelay ? (p.elapsed >= p.delayTime) : (cur.normalizedTime >= p.delayTime);
                    if (ready)
                    {
                        TempPoseSpaceEntered = p.enterPoseSpace;
                        PendingPoseSpaces.RemoveAt(i);
                    }
                }
            }
        }

        private bool ExecuteParameterDriver(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            string typeName)
        {
            if (host.Controller == null) return false;
            var paramMap = BuildParamMap(host.Controller);
            var listObj = GetFieldValue<object>(smb, "parameters");
            if (!(listObj is IEnumerable list)) return false;

            bool mutated = false;
            var changes = new List<string>();

            foreach (var item in list)
            {
                if (item == null) continue;
                string changeType = GetFieldValue<object>(item, "type")?.ToString() ?? "Set";
                string destName = GetFieldValue<string>(item, "name");
                if (string.IsNullOrEmpty(destName) || !paramMap.TryGetValue(destName, out var destParam))
                    continue;

                float val = GetFieldValue<float>(item, "value");
                float minVal = GetFieldValue<float>(item, "valueMin");
                float maxVal = GetFieldValue<float>(item, "valueMax");
                float chance = GetFieldValue<float>(item, "chance");
                bool preventRepeats = GetFieldValue<bool>(item, "preventRepeats");

                switch (changeType)
                {
                    case "Set":
                        ApplyTypedValue(host, destParam, val);
                        changes.Add(destName + "=" + FormatParamValue(destParam.type, val));
                        mutated = true;
                        break;

                    case "Add":
                        if (destParam.type == AnimatorControllerParameterType.Float)
                        {
                            float nextF = host.GetFloat(destName) + val;
                            host.SetFloatDirect(destName, nextF);
                            changes.Add(destName + "→" + nextF.ToString("0.###"));
                            mutated = true;
                        }
                        else if (destParam.type == AnimatorControllerParameterType.Int)
                        {
                            int nextI = host.GetInteger(destName) + Mathf.RoundToInt(val);
                            host.SetIntegerDirect(destName, nextI);
                            changes.Add(destName + "→" + nextI);
                            mutated = true;
                        }
                        break;

                    case "Random":
                        if (destParam.type == AnimatorControllerParameterType.Bool)
                        {
                            bool nextB = UnityEngine.Random.value < Mathf.Clamp01(chance);
                            host.SetBoolDirect(destName, nextB);
                            changes.Add(destName + "=" + nextB);
                            mutated = true;
                        }
                        else if (destParam.type == AnimatorControllerParameterType.Trigger)
                        {
                            if (UnityEngine.Random.value < Mathf.Clamp01(chance))
                            {
                                host.SetTriggerDirect(destName);
                                changes.Add("Trigger:" + destName);
                                mutated = true;
                            }
                        }
                        else if (destParam.type == AnimatorControllerParameterType.Int)
                        {
                            int minI = Mathf.RoundToInt(Mathf.Min(minVal, maxVal));
                            int maxI = Mathf.RoundToInt(Mathf.Max(minVal, maxVal));
                            int picked = PickRandomInt(destName, minI, maxI, preventRepeats);
                            host.SetIntegerDirect(destName, picked);
                            changes.Add(destName + "=" + picked);
                            mutated = true;
                        }
                        else if (destParam.type == AnimatorControllerParameterType.Float)
                        {
                            float lo = Mathf.Min(minVal, maxVal);
                            float hi = Mathf.Max(minVal, maxVal);
                            float pickedF = UnityEngine.Random.Range(lo, hi);
                            host.SetFloatDirect(destName, pickedF);
                            changes.Add(destName + "=" + pickedF.ToString("0.###"));
                            mutated = true;
                        }
                        break;

                    case "Copy":
                        string srcName = GetFieldValue<string>(item, "source");
                        if (string.IsNullOrEmpty(srcName) || !paramMap.TryGetValue(srcName, out var srcParam))
                            break;
                        if (srcParam.type == AnimatorControllerParameterType.Trigger) break;

                        float raw = ReadNumericValue(host, srcParam);
                        bool convertRange = GetFieldValue<bool>(item, "convertRange");
                        if (convertRange)
                        {
                            float sMin = GetFieldValue<float>(item, "sourceMin");
                            float sMax = GetFieldValue<float>(item, "sourceMax");
                            float dMin = GetFieldValue<float>(item, "destMin");
                            float dMax = GetFieldValue<float>(item, "destMax");
                            float t = !Mathf.Approximately(sMax, sMin) ? Mathf.InverseLerp(sMin, sMax, raw) : 0f;
                            raw = Mathf.Lerp(dMin, dMax, t);
                        }
                        ApplyTypedValue(host, destParam, raw);
                        changes.Add(destName + "=" + FormatParamValue(destParam.type, raw));
                        mutated = true;
                        break;
                }
            }

            if (changes.Count > 0)
            {
                AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName, string.Join(", ", changes), false);
            }
            return mutated;
        }

        private int PickRandomInt(string key, int minInclusive, int maxInclusive, bool preventRepeats)
        {
            if (minInclusive >= maxInclusive) return minInclusive;
            int val = UnityEngine.Random.Range(minInclusive, maxInclusive + 1);
            if (preventRepeats && _lastRandomInts.TryGetValue(key, out int prev) && val == prev)
            {
                val = prev + 1 <= maxInclusive ? prev + 1 : minInclusive;
            }
            _lastRandomInts[key] = val;
            return val;
        }

        private void ExecuteLayerControl(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            string typeName)
        {
            if (host.Controller == null) return;
            int targetLayer = GetFieldValue<int>(smb, "layer");
            float goalWeight = Mathf.Clamp01(GetFieldValue<float>(smb, "goalWeight"));
            float duration = Mathf.Max(0f, GetFieldValue<float>(smb, "blendDuration"));

            if (targetLayer >= 1 && targetLayer < host.Controller.layers.Length)
            {
                if (duration <= 0.0001f)
                {
                    ActiveLayerBlends.Remove(targetLayer);
                    host.SetLayerWeightDirect(targetLayer, goalWeight);
                }
                else
                {
                    ActiveLayerBlends[targetLayer] = new LayerWeightBlend
                    {
                        layerIndex = targetLayer,
                        startWeight = host.GetEffectiveLayerWeight(targetLayer),
                        goalWeight = goalWeight,
                        duration = duration,
                        elapsed = 0f
                    };
                }
            }

            AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName,
                "Layer #" + targetLayer + " → Weight " + goalWeight.ToString("0.##") + " (" + duration.ToString("0.##") + "s)", false);
        }

        private void ExecutePlayableLayerControl(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            string typeName)
        {
            string layerName = GetFieldValue<object>(smb, "layer")?.ToString() ?? "Unknown";
            float goalWeight = Mathf.Clamp01(GetFieldValue<float>(smb, "goalWeight"));
            float duration = Mathf.Max(0f, GetFieldValue<float>(smb, "blendDuration"));
            PlayableLayerWeights[layerName] = goalWeight;

            AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName,
                "Playable [" + layerName + "] → Weight " + goalWeight.ToString("0.##") + " (" + duration.ToString("0.##") + "s)", false);
        }

        private void ExecuteTrackingControl(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            string typeName)
        {
            var changes = new List<string>();
            for (int i = 0; i < TrackingFieldNames.Length; i++)
            {
                object val = GetFieldValue<object>(smb, TrackingFieldNames[i]);
                if (val == null) continue;
                string modeStr = val.ToString();
                if (string.Equals(modeStr, "NoChange", StringComparison.Ordinal)) continue;
                TrackingStates[TrackingDisplayNames[i]] = modeStr;
                changes.Add(TrackingDisplayNames[i] + "=" + modeStr);
            }
            if (changes.Count > 0)
            {
                AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName, string.Join(", ", changes), false);
            }
        }

        private void ExecuteLocomotionControl(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            string typeName)
        {
            bool disable = GetFieldValue<bool>(smb, "disableLocomotion");
            LocomotionDisabled = disable;
            AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName,
                "Locomotion: " + (disable ? "Disable" : "Enable"), false);
        }

        private void ExecuteTemporaryPoseSpace(
            StateMachineBehaviour smb,
            IBehaviourHost host,
            int layerIndex,
            string stateName,
            string typeName)
        {
            bool enter = GetFieldValue<bool>(smb, "enterPoseSpace");
            bool fixedDelay = GetFieldValue<bool>(smb, "fixedDelay");
            float delayTime = Mathf.Max(0f, GetFieldValue<float>(smb, "delayTime"));

            if (delayTime <= 0.0001f)
            {
                TempPoseSpaceEntered = enter;
            }
            else
            {
                PendingPoseSpaces.Add(new PendingPoseSpace
                {
                    enterPoseSpace = enter,
                    fixedDelay = fixedDelay,
                    delayTime = delayTime,
                    elapsed = 0f,
                    layerIndex = layerIndex,
                    stateHash = host.GetCurrentStateInfo(layerIndex).fullPathHash
                });
            }

            AddLog(host.ElapsedPreviewTime, layerIndex, stateName, typeName,
                "PoseSpace: " + (enter ? "Enter" : "Exit") + " (Delay " + delayTime.ToString("0.##") + (fixedDelay ? "s)" : "%)"), false);
        }

        private void AddLog(float elapsedTime, int layerIndex, string stateName, string behaviourType, string detail, bool isError)
        {
            Logs.Insert(0, new BehaviourLogEntry
            {
                timestamp = TimeSpan.FromSeconds(Mathf.Max(0f, elapsedTime)).ToString(@"mm\:ss\.ff"),
                layerIndex = layerIndex,
                stateName = string.IsNullOrEmpty(stateName) ? "(SM)" : stateName,
                behaviourType = behaviourType,
                detail = detail,
                isError = isError
            });
            if (Logs.Count > MaxLogEntries)
            {
                Logs.RemoveRange(MaxLogEntries, Logs.Count - MaxLogEntries);
            }
        }

        private static Dictionary<string, AnimatorControllerParameter> BuildParamMap(AnimatorController controller)
        {
            var map = new Dictionary<string, AnimatorControllerParameter>();
            if (controller == null || controller.parameters == null) return map;
            foreach (var p in controller.parameters)
            {
                if (p != null && !string.IsNullOrEmpty(p.name) && !map.ContainsKey(p.name))
                {
                    map[p.name] = p;
                }
            }
            return map;
        }

        private static float ReadNumericValue(IBehaviourHost host, AnimatorControllerParameter p)
        {
            switch (p.type)
            {
                case AnimatorControllerParameterType.Float: return host.GetFloat(p.name);
                case AnimatorControllerParameterType.Int: return host.GetInteger(p.name);
                case AnimatorControllerParameterType.Bool: return host.GetBool(p.name) ? 1f : 0f;
                default: return 0f;
            }
        }

        private static void ApplyTypedValue(IBehaviourHost host, AnimatorControllerParameter p, float value)
        {
            switch (p.type)
            {
                case AnimatorControllerParameterType.Float:
                    host.SetFloatDirect(p.name, value);
                    break;
                case AnimatorControllerParameterType.Int:
                    host.SetIntegerDirect(p.name, Mathf.RoundToInt(value));
                    break;
                case AnimatorControllerParameterType.Bool:
                    host.SetBoolDirect(p.name, !Mathf.Approximately(value, 0f));
                    break;
                case AnimatorControllerParameterType.Trigger:
                    if (!Mathf.Approximately(value, 0f)) host.SetTriggerDirect(p.name);
                    break;
            }
        }

        private static string FormatParamValue(AnimatorControllerParameterType type, float value)
        {
            switch (type)
            {
                case AnimatorControllerParameterType.Bool: return (!Mathf.Approximately(value, 0f)).ToString();
                case AnimatorControllerParameterType.Int: return Mathf.RoundToInt(value).ToString();
                case AnimatorControllerParameterType.Trigger: return "Fire";
                default: return value.ToString("0.###");
            }
        }

        private enum BehaviourKind
        {
            Custom,
            ParameterDriver,
            AnimatorLayerControl,
            PlayableLayerControl,
            TrackingControl,
            LocomotionControl,
            TemporaryPoseSpace,
            PlayAudio
        }

        private static BehaviourKind ClassifyBehaviour(StateMachineBehaviour smb)
        {
            if (smb == null) return BehaviourKind.Custom;
            Type t = smb.GetType();
            while (t != null && t != typeof(StateMachineBehaviour) && t != typeof(object))
            {
                string n = t.Name;
                if (n == "VRCAvatarParameterDriver" || n == "VRC_AvatarParameterDriver")
                    return BehaviourKind.ParameterDriver;
                if (n == "VRCAnimatorLayerControl" || n == "VRC_AnimatorLayerControl")
                    return BehaviourKind.AnimatorLayerControl;
                if (n == "VRCPlayableLayerControl" || n == "VRC_PlayableLayerControl")
                    return BehaviourKind.PlayableLayerControl;
                if (n == "VRCAnimatorTrackingControl" || n == "VRC_AnimatorTrackingControl")
                    return BehaviourKind.TrackingControl;
                if (n == "VRCAnimatorLocomotionControl" || n == "VRC_AnimatorLocomotionControl")
                    return BehaviourKind.LocomotionControl;
                if (n == "VRCAnimatorTemporaryPoseSpace" || n == "VRC_AnimatorTemporaryPoseSpace")
                    return BehaviourKind.TemporaryPoseSpace;
                if (n == "VRCAnimatorPlayAudio" || n == "VRC_AnimatorPlayAudio")
                    return BehaviourKind.PlayAudio;
                t = t.BaseType;
            }
            return BehaviourKind.Custom;
        }

        private static T GetFieldValue<T>(object target, string fieldName)
        {
            if (target == null) return default;
            Type t = target.GetType();
            while (t != null)
            {
                var f = t.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null)
                {
                    object val = f.GetValue(target);
                    if (val is T typed) return typed;
                    if (val == null) return default;
                    try
                    {
                        return (T)Convert.ChangeType(val, typeof(T));
                    }
                    catch
                    {
                        return default;
                    }
                }
                t = t.BaseType;
            }
            return default;
        }
    }
}
