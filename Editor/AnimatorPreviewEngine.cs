using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Mitsuki.AnimTester.Editor
{
    internal sealed class TransitionHistoryEntry
    {
        public string timestamp;
        public int layerIndex;
        public string fromState;
        public string toState;
    }

    internal sealed class AnimatorPreviewEngine : IBehaviourHost
    {
        private const int MaxHistoryEntries = 20;

        public AnimatorController Controller { get; private set; }
        public Animator TargetAnimator { get; private set; }
        public Animator ActiveAnimator => _activeAnimator;
        public bool IsPreviewing { get; private set; }
        public bool IsScenePreview => TargetAnimator != null;
        public bool IsPlaying { get; set; } = true;
        public float PlaybackSpeed { get; set; } = 1f;
        public bool SoloSelectedLayer { get; set; }
        public int SelectedLayerIndex { get; set; }
        public bool SimulateBehaviours { get; set; } = true;
        public bool InvokeCustomBehaviours { get; set; }
        public string LastStatusMessage { get; set; }
        public MessageType LastStatusType { get; set; } = MessageType.None;
        public float ElapsedPreviewTime { get; private set; }

        public AnimatorBehaviourSimulator BehaviourSimulator { get; } = new AnimatorBehaviourSimulator();
        public readonly Dictionary<int, float> LayerWeightOverrides = new Dictionary<int, float>();
        public readonly List<TransitionHistoryEntry> History = new List<TransitionHistoryEntry>();
        public Func<int, LayerAnalysisResult> AnalysisProvider { get; set; }
        public event Action OnUpdated;

        private AnimationModeDriver _driver;
        private PlayableGraph _graph;
        private AnimatorControllerPlayable _controllerPlayable;
        private GameObject _dummyObject;
        private Animator _activeAnimator;

        private bool _origAnimatorEnabled;
        private AnimatorCullingMode _origCullingMode;
        private double _lastTickTime;
        private int _lastRecordedLayer = -1;
        private int _lastRecordedStateHash;
        private string _lastRecordedStateName;

        private readonly Dictionary<string, bool> _localTriggerPending = new Dictionary<string, bool>();
        private readonly Dictionary<int, int> _layerLastHash = new Dictionary<int, int>();
        private readonly Dictionary<int, StateEntry> _layerLastState = new Dictionary<int, StateEntry>();
        private int _behaviourEvalDepth;

        public bool StartPreview(AnimatorController controller, Animator targetAnimator, out string errorMessage)
        {
            errorMessage = null;
            StopPreview();

            if (controller == null)
            {
                errorMessage = "AnimatorController が選択されていません。";
                SetStatus(errorMessage, MessageType.Warning);
                return false;
            }

            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                errorMessage = "Playモード中または移行中は Edit Mode プレビューを開始できません。";
                SetStatus(errorMessage, MessageType.Warning);
                return false;
            }

            Controller = controller;
            TargetAnimator = targetAnimator;

            Animator activeAnimator;
            if (targetAnimator != null)
            {
                if (AnimationMode.InAnimationMode())
                {
                    errorMessage = "他の AnimationMode（Animation ウィンドウ等）が有効です。閉じてからプレビューを開始してください。";
                    SetStatus(errorMessage, MessageType.Warning);
                    Controller = null;
                    TargetAnimator = null;
                    return false;
                }

                _driver = ScriptableObject.CreateInstance<AnimationModeDriver>();
                _driver.hideFlags = HideFlags.HideAndDontSave;
                AnimationMode.StartAnimationMode(_driver);

                RegisterControllerBindings(controller, targetAnimator);

                _origAnimatorEnabled = targetAnimator.enabled;
                _origCullingMode = targetAnimator.cullingMode;
                targetAnimator.enabled = true;
                targetAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                activeAnimator = targetAnimator;
            }
            else
            {
                _dummyObject = new GameObject("__AnimTester_PreviewDummy__")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                activeAnimator = _dummyObject.AddComponent<Animator>();
                activeAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }

            _graph = PlayableGraph.Create("Mitsuki.AnimTester");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);

            _activeAnimator = activeAnimator;
            var output = AnimationPlayableOutput.Create(_graph, "Animation", activeAnimator);
            _controllerPlayable = AnimatorControllerPlayable.Create(_graph, controller);
            output.SetSourcePlayable(_controllerPlayable);
            _graph.Play();

            IsPreviewing = true;
            IsPlaying = true;
            ElapsedPreviewTime = 0f;
            _lastTickTime = EditorApplication.timeSinceStartup;
            _lastRecordedLayer = -1;
            _lastRecordedStateHash = 0;
            _lastRecordedStateName = null;
            _localTriggerPending.Clear();
            _layerLastHash.Clear();
            _layerLastState.Clear();
            _behaviourEvalDepth = 0;
            BehaviourSimulator.Reset();

            ResetParametersToDefault(evaluateImmediately: false);
            ApplyLayerWeights();
            EvaluateGraph(0f);
            if (SimulateBehaviours)
            {
                if (ProcessStateChangeBehaviours(isInitial: true))
                {
                    EvaluateGraph(0.001f);
                }
            }

            EditorApplication.update += OnEditorUpdate;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorSceneManager.sceneSaving += OnSceneSaving;

            SetStatus(
                IsScenePreview
                    ? "Scene プレビュー中 (AnimationMode で元のポーズは保護されています)"
                    : "コントローラー単体テスト中 (Target Animator 未指定)",
                MessageType.Info);
            return true;
        }

        public void StopPreview()
        {
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            EditorSceneManager.sceneSaving -= OnSceneSaving;

            if (_graph.IsValid())
            {
                _graph.Destroy();
            }
            _controllerPlayable = AnimatorControllerPlayable.Null;

            if (TargetAnimator != null)
            {
                TargetAnimator.enabled = _origAnimatorEnabled;
                TargetAnimator.cullingMode = _origCullingMode;
            }

            if (_driver != null)
            {
                if (AnimationMode.InAnimationMode(_driver))
                {
                    AnimationMode.StopAnimationMode(_driver);
                }
                Object.DestroyImmediate(_driver);
                _driver = null;
            }

            if (_dummyObject != null)
            {
                Object.DestroyImmediate(_dummyObject);
                _dummyObject = null;
            }

            IsPreviewing = false;
            Controller = null;
            TargetAnimator = null;
            _activeAnimator = null;
            _lastRecordedLayer = -1;
            _lastRecordedStateHash = 0;
            _lastRecordedStateName = null;
            _localTriggerPending.Clear();
            _layerLastHash.Clear();
            _layerLastState.Clear();
            _behaviourEvalDepth = 0;

            SceneView.RepaintAll();
        }

        public void SetStatus(string message, MessageType type)
        {
            LastStatusMessage = message;
            LastStatusType = type;
        }

        public void ClearStatus()
        {
            LastStatusMessage = null;
            LastStatusType = MessageType.None;
        }

        public void ClearHistory()
        {
            History.Clear();
        }

        public void Step(float deltaTime)
        {
            if (!IsPreviewing || !_graph.IsValid() || !_controllerPlayable.IsValid()) return;
            EvaluateGraph(deltaTime);
            OnUpdated?.Invoke();
        }

        public void ApplyLayerWeights()
        {
            if (!IsPreviewing || Controller == null || !_controllerPlayable.IsValid()) return;
            int layerCount = Controller.layers.Length;
            for (int i = 1; i < layerCount; i++)
            {
                float w;
                if (SoloSelectedLayer)
                {
                    if (i == SelectedLayerIndex)
                    {
                        w = LayerWeightOverrides.TryGetValue(i, out var ov) ? ov : 1f;
                    }
                    else
                    {
                        w = 0f;
                    }
                }
                else
                {
                    w = LayerWeightOverrides.TryGetValue(i, out var ov) ? ov : Controller.layers[i].defaultWeight;
                }
                _controllerPlayable.SetLayerWeight(i, Mathf.Clamp01(w));
            }
            EvaluateGraph(0.0001f);
        }

        public float GetEffectiveLayerWeight(int layerIndex)
        {
            if (layerIndex == 0) return 1f;
            if (Controller == null || layerIndex < 0 || layerIndex >= Controller.layers.Length) return 0f;
            if (LayerWeightOverrides.TryGetValue(layerIndex, out var ov)) return ov;
            return Controller.layers[layerIndex].defaultWeight;
        }

        public void SetLayerWeightOverride(int layerIndex, float weight)
        {
            if (layerIndex <= 0) return;
            LayerWeightOverrides[layerIndex] = Mathf.Clamp01(weight);
            ApplyLayerWeights();
        }

        public void ResetParametersToDefault(bool evaluateImmediately = true)
        {
            if (!IsPreviewing || Controller == null || !_controllerPlayable.IsValid()) return;
            foreach (var p in Controller.parameters)
            {
                if (p == null) continue;
                switch (p.type)
                {
                    case AnimatorControllerParameterType.Float:
                        _controllerPlayable.SetFloat(p.name, p.defaultFloat);
                        break;
                    case AnimatorControllerParameterType.Int:
                        _controllerPlayable.SetInteger(p.name, p.defaultInt);
                        break;
                    case AnimatorControllerParameterType.Bool:
                        _controllerPlayable.SetBool(p.name, p.defaultBool);
                        break;
                    case AnimatorControllerParameterType.Trigger:
                        _controllerPlayable.ResetTrigger(p.name);
                        _localTriggerPending[p.name] = false;
                        break;
                }
            }
            if (evaluateImmediately)
            {
                EvaluateGraph(0.0001f);
            }
        }

        public void ResetLayerToDefaultState(LayerAnalysisResult analysis)
        {
            if (!IsPreviewing || analysis == null || analysis.defaultState == null || !_controllerPlayable.IsValid()) return;
            var entry = FindEntryForState(analysis, analysis.defaultState);
            int hash = entry != null ? entry.fullPathHash : analysis.defaultState.nameHash;
            _controllerPlayable.Play(hash, analysis.layerIndex, 0f);
            EvaluateGraph(0.0001f);
        }

        public void JumpToState(int layerIndex, StateEntry stateEntry)
        {
            if (!IsPreviewing || stateEntry == null || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.Play(stateEntry.fullPathHash, layerIndex, 0f);
            EvaluateGraph(0.0001f);
        }

        public float GetFloat(string name) => IsPreviewing && _controllerPlayable.IsValid() ? _controllerPlayable.GetFloat(name) : 0f;
        public int GetInteger(string name) => IsPreviewing && _controllerPlayable.IsValid() ? _controllerPlayable.GetInteger(name) : 0;
        public bool GetBool(string name) => IsPreviewing && _controllerPlayable.IsValid() && _controllerPlayable.GetBool(name);
        public bool IsTriggerPending(string name) => _localTriggerPending.TryGetValue(name, out var v) && v;

        public void SetFloat(string name, float value)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetFloat(name, value);
            EvaluateGraph(0.0001f);
        }

        public void SetInteger(string name, int value)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetInteger(name, value);
            EvaluateGraph(0.0001f);
        }

        public void SetBool(string name, bool value)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetBool(name, value);
            EvaluateGraph(0.0001f);
        }

        public void SetTrigger(string name)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetTrigger(name);
            _localTriggerPending[name] = true;
            EvaluateGraph(0.0001f);
        }

        public void ResetTrigger(string name)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.ResetTrigger(name);
            _localTriggerPending[name] = false;
            EvaluateGraph(0.0001f);
        }

        public void SetFloatDirect(string name, float value)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetFloat(name, value);
        }

        public void SetIntegerDirect(string name, int value)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetInteger(name, value);
        }

        public void SetBoolDirect(string name, bool value)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetBool(name, value);
        }

        public void SetTriggerDirect(string name)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return;
            _controllerPlayable.SetTrigger(name);
            _localTriggerPending[name] = true;
        }

        public void SetLayerWeightDirect(int layerIndex, float weight)
        {
            if (!IsPreviewing || Controller == null || !_controllerPlayable.IsValid()) return;
            if (layerIndex <= 0 || layerIndex >= Controller.layers.Length) return;
            float clamped = Mathf.Clamp01(weight);
            LayerWeightOverrides[layerIndex] = clamped;
            if (!SoloSelectedLayer || layerIndex == SelectedLayerIndex)
            {
                _controllerPlayable.SetLayerWeight(layerIndex, clamped);
            }
        }

        public void ManualExecuteBehaviour(StateMachineBehaviour smb, int layerIndex, StateEntry stateEntry)
        {
            if (!IsPreviewing || smb == null) return;
            BehaviourSimulator.ExecuteSingleBehaviour(
                smb,
                this,
                layerIndex,
                stateEntry != null ? stateEntry.name : string.Empty,
                InvokeCustomBehaviours,
                out _);
            EvaluateGraph(0.001f);
        }

        public bool IsInTransition(int layerIndex)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return false;
            return _controllerPlayable.IsInTransition(layerIndex);
        }

        public AnimatorStateInfo GetCurrentStateInfo(int layerIndex)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return default;
            return _controllerPlayable.GetCurrentAnimatorStateInfo(layerIndex);
        }

        public AnimatorStateInfo GetNextStateInfo(int layerIndex)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return default;
            return _controllerPlayable.GetNextAnimatorStateInfo(layerIndex);
        }

        public AnimatorTransitionInfo GetTransitionInfo(int layerIndex)
        {
            if (!IsPreviewing || !_controllerPlayable.IsValid()) return default;
            return _controllerPlayable.GetAnimatorTransitionInfo(layerIndex);
        }

        public bool TriggerTransition(
            TransitionEntry entry,
            LayerAnalysisResult analysis,
            bool skipExitTime,
            out string statusMessage)
        {
            statusMessage = null;
            if (!IsPreviewing || !_controllerPlayable.IsValid() || Controller == null || analysis == null || entry == null)
            {
                statusMessage = "プレビューが有効ではありません。";
                return false;
            }

            if (entry.isMuted)
            {
                statusMessage = "このトランジションは Mute されているため遷移できません。";
                SetStatus(statusMessage, MessageType.Warning);
                return false;
            }

            var paramMap = new Dictionary<string, AnimatorControllerParameter>();
            foreach (var p in Controller.parameters)
            {
                if (p != null && !string.IsNullOrEmpty(p.name) && !paramMap.ContainsKey(p.name))
                {
                    paramMap[p.name] = p;
                }
            }

            SolveResult solved = ConditionSolver.Solve(
                entry.conditions,
                paramMap,
                GetFloat,
                GetInteger,
                GetBool);

            if (!solved.success)
            {
                statusMessage = solved.errorMessage;
                SetStatus(statusMessage, MessageType.Error);
                return false;
            }

            int layerIndex = analysis.layerIndex;

            if (!entry.isAnyState && !entry.isEntry && entry.sourceState != null)
            {
                var curInfo = _controllerPlayable.GetCurrentAnimatorStateInfo(layerIndex);
                var curEntry = AnimatorLayerAnalyzer.FindStateByStateInfo(analysis, curInfo);
                if (curEntry == null || curEntry.state != entry.sourceState)
                {
                    var srcEntry = FindEntryForState(analysis, entry.sourceState);
                    int srcHash = srcEntry != null ? srcEntry.fullPathHash : entry.sourceState.nameHash;
                    _controllerPlayable.Play(srcHash, layerIndex, 0f);
                    EvaluateGraph(0f);
                }
            }

            foreach (var kvp in solved.floatUpdates)
            {
                _controllerPlayable.SetFloat(kvp.Key, kvp.Value);
            }
            foreach (var kvp in solved.intUpdates)
            {
                _controllerPlayable.SetInteger(kvp.Key, kvp.Value);
            }
            foreach (var kvp in solved.boolUpdates)
            {
                _controllerPlayable.SetBool(kvp.Key, kvp.Value);
            }
            foreach (var trig in solved.triggersToFire)
            {
                _controllerPlayable.SetTrigger(trig);
                _localTriggerPending[trig] = true;
            }

            if (entry.conditions.Length == 0 && !entry.hasExitTime)
            {
                if (entry.resolvedDestinationState != null)
                {
                    var destEntry = FindEntryForState(analysis, entry.resolvedDestinationState);
                    int destHash = destEntry != null ? destEntry.fullPathHash : entry.resolvedDestinationState.nameHash;
                    if (entry.hasFixedDuration)
                    {
                        _controllerPlayable.CrossFadeInFixedTime(destHash, entry.duration, layerIndex);
                    }
                    else
                    {
                        _controllerPlayable.CrossFade(destHash, entry.duration, layerIndex);
                    }
                    statusMessage = "条件なし・ExitTimeなしのため CrossFade で遷移しました。";
                    SetStatus(statusMessage, MessageType.Info);
                }
            }
            else if (entry.hasExitTime && skipExitTime && !entry.isAnyState && !entry.isEntry)
            {
                var curInfo = _controllerPlayable.GetCurrentAnimatorStateInfo(layerIndex);
                if (curInfo.normalizedTime < entry.exitTime)
                {
                    float targetNorm = Mathf.Max(0f, entry.exitTime - 0.002f);
                    _controllerPlayable.Play(curInfo.fullPathHash, layerIndex, targetNorm);
                    EvaluateGraph(0f);
                    EvaluateGraph(0.02f);
                }
            }

            EvaluateGraph(0.016f);
            return true;
        }

        private void EvaluateGraph(float deltaTime)
        {
            if (!_graph.IsValid() || !_controllerPlayable.IsValid()) return;

            if (SimulateBehaviours && deltaTime > 0f)
            {
                BehaviourSimulator.Tick(deltaTime, this);
            }

            if (IsScenePreview && AnimationMode.InAnimationMode(_driver))
            {
                AnimationMode.BeginSampling();
                _graph.Evaluate(deltaTime);
                AnimationMode.EndSampling();
            }
            else
            {
                _graph.Evaluate(deltaTime);
            }

            ElapsedPreviewTime += Mathf.Max(0f, deltaTime);
            SyncTriggerPendingCache();
            TrackStateHistory();

            if (SimulateBehaviours && _behaviourEvalDepth == 0)
            {
                bool paramsMutated = ProcessStateChangeBehaviours(isInitial: false);
                if (InvokeCustomBehaviours && deltaTime > 0f)
                {
                    InvokeActiveCustomStateUpdates();
                }

                if (paramsMutated)
                {
                    _behaviourEvalDepth++;
                    try
                    {
                        EvaluateGraph(0.001f);
                    }
                    finally
                    {
                        _behaviourEvalDepth--;
                    }
                    return;
                }
            }

            if (IsScenePreview)
            {
                SceneView.RepaintAll();
            }
        }

        private bool ProcessStateChangeBehaviours(bool isInitial)
        {
            if (Controller == null || Controller.layers == null || !_controllerPlayable.IsValid()) return false;

            int startLayer = SoloSelectedLayer ? Mathf.Clamp(SelectedLayerIndex, 0, Controller.layers.Length - 1) : 0;
            int endLayer = SoloSelectedLayer ? startLayer : Controller.layers.Length - 1;
            bool anyMutated = false;

            for (int i = startLayer; i <= endLayer; i++)
            {
                var analysis = AnalysisProvider != null ? AnalysisProvider(i) : AnimatorLayerAnalyzer.Analyze(Controller, i);
                if (analysis == null) continue;

                var info = _controllerPlayable.GetCurrentAnimatorStateInfo(i);
                var curEntry = AnimatorLayerAnalyzer.FindStateByStateInfo(analysis, info);

                _layerLastHash.TryGetValue(i, out int prevHash);
                _layerLastState.TryGetValue(i, out StateEntry prevEntry);

                if (!isInitial && info.fullPathHash == prevHash) continue;

                if (!isInitial && prevEntry != null && InvokeCustomBehaviours)
                {
                    BehaviourSimulator.ExecuteStateExit(prevEntry.behaviours, this, i, prevEntry.name, InvokeCustomBehaviours);
                }

                _layerLastHash[i] = info.fullPathHash;
                _layerLastState[i] = curEntry;

                if (curEntry != null)
                {
                    if (curEntry.ownerStateMachine != null &&
                        (isInitial || prevEntry == null || prevEntry.ownerStateMachine != curEntry.ownerStateMachine) &&
                        analysis.machineBehaviours.TryGetValue(curEntry.ownerStateMachine, out var smBehaviours) &&
                        smBehaviours != null && smBehaviours.Length > 0)
                    {
                        if (BehaviourSimulator.ExecuteStateEnter(smBehaviours, this, i, curEntry.ownerStateMachine.name, InvokeCustomBehaviours))
                        {
                            anyMutated = true;
                        }
                    }

                    if (curEntry.behaviours != null && curEntry.behaviours.Length > 0)
                    {
                        if (BehaviourSimulator.ExecuteStateEnter(curEntry.behaviours, this, i, curEntry.name, InvokeCustomBehaviours))
                        {
                            anyMutated = true;
                        }
                    }
                }
            }

            return anyMutated;
        }

        private void InvokeActiveCustomStateUpdates()
        {
            foreach (var kvp in _layerLastState)
            {
                if (kvp.Value != null && kvp.Value.behaviours != null && kvp.Value.behaviours.Length > 0)
                {
                    BehaviourSimulator.ExecuteStateUpdate(kvp.Value.behaviours, this, kvp.Key, kvp.Value.name, true);
                }
            }
        }

        private void SyncTriggerPendingCache()
        {
            if (Controller == null || !_controllerPlayable.IsValid()) return;
            foreach (var p in Controller.parameters)
            {
                if (p != null && p.type == AnimatorControllerParameterType.Trigger)
                {
                    _localTriggerPending[p.name] = _controllerPlayable.GetBool(p.name);
                }
            }
        }

        private void TrackStateHistory()
        {
            if (Controller == null || SelectedLayerIndex < 0 || SelectedLayerIndex >= Controller.layers.Length) return;

            var info = _controllerPlayable.GetCurrentAnimatorStateInfo(SelectedLayerIndex);
            string resolvedName = ResolveStateName(SelectedLayerIndex, info);

            if (_lastRecordedLayer != SelectedLayerIndex)
            {
                _lastRecordedLayer = SelectedLayerIndex;
                _lastRecordedStateHash = info.fullPathHash;
                _lastRecordedStateName = resolvedName;
                return;
            }

            if (info.fullPathHash != 0 && info.fullPathHash != _lastRecordedStateHash)
            {
                History.Insert(0, new TransitionHistoryEntry
                {
                    timestamp = TimeSpan.FromSeconds(ElapsedPreviewTime).ToString(@"mm\:ss\.ff"),
                    layerIndex = SelectedLayerIndex,
                    fromState = string.IsNullOrEmpty(_lastRecordedStateName) ? "(Unknown)" : _lastRecordedStateName,
                    toState = resolvedName
                });
                if (History.Count > MaxHistoryEntries)
                {
                    History.RemoveRange(MaxHistoryEntries, History.Count - MaxHistoryEntries);
                }
                _lastRecordedStateHash = info.fullPathHash;
                _lastRecordedStateName = resolvedName;
            }
        }

        private string ResolveStateName(int layerIndex, AnimatorStateInfo info)
        {
            var analysis = AnalysisProvider != null
                ? AnalysisProvider(layerIndex)
                : AnimatorLayerAnalyzer.Analyze(Controller, layerIndex);
            var entry = AnimatorLayerAnalyzer.FindStateByStateInfo(analysis, info);
            if (entry != null) return entry.name;
            return "Hash:" + info.shortNameHash;
        }

        private static StateEntry FindEntryForState(LayerAnalysisResult analysis, AnimatorState state)
        {
            if (analysis == null || state == null) return null;
            foreach (var s in analysis.states)
            {
                if (s.state == state) return s;
            }
            return null;
        }

        private void OnEditorUpdate()
        {
            if (!IsPreviewing)
            {
                StopPreview();
                return;
            }

            if (Controller == null || (IsScenePreview && TargetAnimator == null))
            {
                StopPreview();
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            float dt = Mathf.Clamp((float)(now - _lastTickTime), 0f, 0.05f);
            _lastTickTime = now;

            if (IsPlaying)
            {
                Step(dt * Mathf.Max(0.01f, PlaybackSpeed));
            }
        }

        private void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.EnteredPlayMode)
            {
                StopPreview();
            }
        }

        private void OnBeforeAssemblyReload()
        {
            StopPreview();
        }

        private void OnSceneSaving(Scene scene, string path)
        {
            StopPreview();
        }

        private static void RegisterControllerBindings(AnimatorController controller, Animator targetAnimator)
        {
            if (controller == null || targetAnimator == null) return;

            GameObject rootGo = targetAnimator.gameObject;
            var clips = controller.animationClips;
            var seenClips = new HashSet<AnimationClip>();
            var seenBindings = new HashSet<EditorCurveBinding>();
            bool needsHumanoidSkeleton = false;

            if (clips != null)
            {
                foreach (var clip in clips)
                {
                    if (clip == null || !seenClips.Add(clip)) continue;
                    if (clip.isHumanMotion) needsHumanoidSkeleton = true;

                    foreach (var b in AnimationUtility.GetCurveBindings(clip))
                    {
                        if (b.type == typeof(Animator))
                        {
                            needsHumanoidSkeleton = true;
                            continue;
                        }

                        if (b.type == typeof(Transform) &&
                            (b.propertyName.StartsWith("localEulerAnglesRaw.", StringComparison.Ordinal) ||
                             b.propertyName.StartsWith("localEulerAnglesBaked.", StringComparison.Ordinal)))
                        {
                            RegisterRotationBindings(rootGo, b.path, seenBindings);
                            continue;
                        }

                        if (seenBindings.Add(b))
                        {
                            AnimationMode.AddEditorCurveBinding(rootGo, b);
                        }
                    }

                    foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                    {
                        if (seenBindings.Add(b))
                        {
                            AnimationMode.AddEditorCurveBinding(rootGo, b);
                        }
                    }
                }
            }

            if (needsHumanoidSkeleton && targetAnimator.isHuman)
            {
                RegisterTransformTRS(rootGo, string.Empty, seenBindings);
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    Transform bone = targetAnimator.GetBoneTransform((HumanBodyBones)i);
                    if (bone == null) continue;
                    string path = AnimationUtility.CalculateTransformPath(bone, targetAnimator.transform);
                    RegisterTransformTRS(rootGo, path, seenBindings);
                }
            }
        }

        private static void RegisterRotationBindings(GameObject rootGo, string path, HashSet<EditorCurveBinding> seenBindings)
        {
            string[] props = { "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w" };
            foreach (var prop in props)
            {
                var binding = EditorCurveBinding.FloatCurve(path, typeof(Transform), prop);
                if (seenBindings.Add(binding))
                {
                    AnimationMode.AddEditorCurveBinding(rootGo, binding);
                }
            }
        }

        private static void RegisterTransformTRS(GameObject rootGo, string path, HashSet<EditorCurveBinding> seenBindings)
        {
            string[] props =
            {
                "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z",
                "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w",
                "m_LocalScale.x", "m_LocalScale.y", "m_LocalScale.z"
            };
            foreach (var prop in props)
            {
                var binding = EditorCurveBinding.FloatCurve(path, typeof(Transform), prop);
                if (seenBindings.Add(binding))
                {
                    AnimationMode.AddEditorCurveBinding(rootGo, binding);
                }
            }
        }
    }
}
