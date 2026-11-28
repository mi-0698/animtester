using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace Mitsuki.AnimTester.Editor
{
    internal sealed class AnimatorLayerTesterWindow : EditorWindow
    {
        private readonly AnimatorPreviewEngine _engine = new AnimatorPreviewEngine();
        private readonly AnimatorGraphView _graphView = new AnimatorGraphView();

        private Animator _targetAnimator;
        private AnimatorController _controller;
        private int _selectedLayerIndex;
        private string _layerSearch = string.Empty;
        private bool _skipExitTime = true;
        private bool _showAllParameters;
        private bool _showRightPanel = true;
        private bool _showHistoryFoldout;
        private bool _showBehaviourLogFoldout;

        private float _leftPaneWidth = 265f;
        private float _rightPaneWidth = 285f;
        private float _leftSplitRatio = 0.45f;
        private bool _draggingLeftSplitter;
        private bool _draggingRightSplitter;
        private bool _draggingLeftVertSplitter;

        private Vector2 _layerScroll;
        private Vector2 _paramScroll;
        private Vector2 _rightScroll;

        private LayerAnalysisResult _analysis;
        private readonly Dictionary<int, LayerAnalysisResult> _layerAnalysisCache = new Dictionary<int, LayerAnalysisResult>();
        private AnimatorController _cachedForController;
        private List<VrcAvatarHelper.PlayableLayerItem> _vrcLayers = new List<VrcAvatarHelper.PlayableLayerItem>();
        private Animator _vrcLayersCachedFor;

        private readonly Dictionary<string, float> _idleFloatValues = new Dictionary<string, float>();
        private readonly Dictionary<string, int> _idleIntValues = new Dictionary<string, int>();
        private readonly Dictionary<string, bool> _idleBoolValues = new Dictionary<string, bool>();

        private TransitionEntry _hoveredCardTransition;
        private TransitionEntry _nextHoveredCardTransition;

        private Rect _cachedBodyRect;
        private readonly List<Action> _pendingGuiActions = new List<Action>();

        private GUIStyle _cardStyle;
        private GUIStyle _badgeStyle;
        private GUIStyle _layerItemStyle;
        private GUIStyle _layerItemSelectedStyle;
        private GUIStyle _miniBoldStyle;

        [MenuItem("Tools/Mitsuki/Animator Layer Tester")]
        [MenuItem("Window/Animation/Animator Layer Tester")]
        public static void OpenWindow()
        {
            var win = GetWindow<AnimatorLayerTesterWindow>("Animator Layer Tester");
            win.minSize = new Vector2(940f, 520f);
            win.Show();
        }

        private void OnEnable()
        {
            wantsMouseMove = true;
            _engine.OnUpdated += Repaint;
            _engine.AnalysisProvider = GetCachedLayerAnalysis;

            _graphView.OnTriggerTransition += HandleGraphTriggerTransition;
            _graphView.OnJumpToState += HandleGraphJumpToState;
            _graphView.OnSelectStateAsset += state => Selection.activeObject = state;
            _graphView.OnDeferMutation = EnqueueAction;
            _graphView.OnSelectionChanged += Repaint;
            _graphView.OnRequestRepaint += Repaint;

            TryAutoPopulateFromSelection(onlyIfEmpty: true);
            RefreshAnalysis(force: true);
        }

        private void OnDisable()
        {
            _engine.OnUpdated -= Repaint;
            _engine.AnalysisProvider = null;
            _graphView.OnTriggerTransition -= HandleGraphTriggerTransition;
            _graphView.OnJumpToState -= HandleGraphJumpToState;
            _graphView.OnDeferMutation = null;
            _graphView.OnSelectionChanged -= Repaint;
            _graphView.OnRequestRepaint -= Repaint;
            _engine.StopPreview();
        }

        private void OnGUI()
        {
            InitStyles();
            HandleHotRestartIfNeeded();

            if (Event.current.type == EventType.Layout)
            {
                _nextHoveredCardTransition = null;
            }

            DrawTopToolbar();
            DrawStatusBanner();

            if (_controller == null)
            {
                EditorGUILayout.Space(20f);
                EditorGUILayout.HelpBox(
                    "テストしたい AnimatorController（または Animator を持つ GameObject）を選択してください。\n" +
                    "Playモードに入らずに、Unity Animator 風のグラフでステート遷移と使用パラメーターをテストできます。",
                    MessageType.Info);
                return;
            }

            if (_controller.layers == null || _controller.layers.Length == 0)
            {
                EditorGUILayout.HelpBox("選択された AnimatorController にレイヤーが存在しません。", MessageType.Warning);
                return;
            }

            if (_selectedLayerIndex < 0 || _selectedLayerIndex >= _controller.layers.Length)
            {
                _selectedLayerIndex = 0;
            }

            RefreshAnalysis(force: false);

            Rect rawBodyRect = GUILayoutUtility.GetRect(10f, 10f, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            if (rawBodyRect.width > 10f && rawBodyRect.height > 10f)
            {
                _cachedBodyRect = rawBodyRect;
            }
            Rect bodyRect = (_cachedBodyRect.width > 10f && _cachedBodyRect.height > 10f)
                ? _cachedBodyRect
                : new Rect(0f, 72f, Mathf.Max(600f, position.width), Mathf.Max(300f, position.height - 72f));

            DrawThreePaneBody(bodyRect);

            if (Event.current.type == EventType.Repaint && _nextHoveredCardTransition != _hoveredCardTransition)
            {
                _hoveredCardTransition = _nextHoveredCardTransition;
                Repaint();
            }

            FlushPendingActions();
        }

        private void EnqueueAction(Action action)
        {
            if (action != null)
            {
                _pendingGuiActions.Add(action);
            }
        }

        private void FlushPendingActions()
        {
            if (_pendingGuiActions.Count == 0) return;
            var batch = new List<Action>(_pendingGuiActions);
            _pendingGuiActions.Clear();
            foreach (var act in batch)
            {
                act?.Invoke();
            }
            Repaint();
        }

        private void InitStyles()
        {
            if (_cardStyle != null) return;

            _cardStyle = new GUIStyle("HelpBox")
            {
                padding = new RectOffset(8, 8, 6, 6),
                margin = new RectOffset(2, 2, 2, 2)
            };

            _badgeStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(4, 4, 1, 1)
            };

            _layerItemStyle = new GUIStyle("Button")
            {
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(7, 5, 4, 4),
                margin = new RectOffset(2, 2, 1, 1),
                richText = true
            };

            _layerItemSelectedStyle = new GUIStyle(_layerItemStyle)
            {
                fontStyle = FontStyle.Bold
            };

            _miniBoldStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                fontStyle = FontStyle.Bold
            };
        }

        private void HandleHotRestartIfNeeded()
        {
            if (!_engine.IsPreviewing) return;
            if (_engine.Controller != _controller || _engine.TargetAnimator != _targetAnimator)
            {
                _engine.StartPreview(_controller, _targetAnimator, out _);
                _engine.SelectedLayerIndex = _selectedLayerIndex;
                _engine.ApplyLayerWeights();
            }
        }

        private void DrawTopToolbar()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // Row 1: Target Animator + Controller + Preview Button
            EditorGUILayout.BeginHorizontal();
            EditorGUI.BeginChangeCheck();
            var newAnimator = (Animator)EditorGUILayout.ObjectField(
                new GUIContent("Target", "Scene上のAnimator (任意)"),
                _targetAnimator,
                typeof(Animator),
                true,
                GUILayout.MinWidth(180f));
            if (EditorGUI.EndChangeCheck())
            {
                EnqueueAction(() =>
                {
                    _targetAnimator = newAnimator;
                    if (_targetAnimator != null && _targetAnimator.runtimeAnimatorController is AnimatorController ac)
                    {
                        SelectController(ac);
                    }
                    RefreshVrcLayers(force: true);
                    RefreshAnalysis(force: true);
                });
            }

            if (GUILayout.Button("選択中から取得", GUILayout.Width(104f)))
            {
                EnqueueAction(() =>
                {
                    TryAutoPopulateFromSelection(onlyIfEmpty: false);
                    RefreshAnalysis(force: true);
                });
            }

            EditorGUI.BeginChangeCheck();
            var newController = (AnimatorController)EditorGUILayout.ObjectField(
                new GUIContent("Controller"),
                _controller,
                typeof(AnimatorController),
                false,
                GUILayout.MinWidth(180f));
            if (EditorGUI.EndChangeCheck())
            {
                EnqueueAction(() =>
                {
                    SelectController(newController);
                    RefreshAnalysis(force: true);
                });
            }

            GUI.enabled = _controller != null;
            if (!_engine.IsPreviewing)
            {
                GUI.backgroundColor = new Color(0.50f, 0.90f, 0.58f);
                if (GUILayout.Button("▶ プレビュー開始", GUILayout.Width(122f), GUILayout.Height(19f)))
                {
                    EnqueueAction(() => StartPreviewWithIdleSync());
                }
                GUI.backgroundColor = Color.white;
            }
            else
            {
                GUI.backgroundColor = new Color(1f, 0.55f, 0.55f);
                if (GUILayout.Button("■ プレビュー停止", GUILayout.Width(122f), GUILayout.Height(19f)))
                {
                    EnqueueAction(() =>
                    {
                        _engine.StopPreview();
                        _engine.ClearStatus();
                    });
                }
                GUI.backgroundColor = Color.white;
            }
            GUI.enabled = true;
            EditorGUILayout.EndHorizontal();

            // Row 1.5 (optional): VRC Playable Layers
            RefreshVrcLayers(force: false);
            if (_vrcLayers.Count > 0)
            {
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("VRC Layers:", EditorStyles.miniLabel, GUILayout.Width(72f));
                foreach (var item in _vrcLayers)
                {
                    bool isCurrent = item.controller == _controller;
                    GUI.backgroundColor = isCurrent ? new Color(0.45f, 0.85f, 1f) : Color.white;
                    if (GUILayout.Button(item.label, EditorStyles.miniButton, GUILayout.Height(18f)))
                    {
                        var capturedCtrl = item.controller;
                        EnqueueAction(() =>
                        {
                            SelectController(capturedCtrl);
                            RefreshAnalysis(force: true);
                        });
                    }
                    GUI.backgroundColor = Color.white;
                }
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndHorizontal();
            }

            // Row 2: Playback & Panel Controls
            if (_controller != null)
            {
                EditorGUILayout.BeginHorizontal();

                if (_engine.IsPreviewing)
                {
                    string playLabel = _engine.IsPlaying ? "⏸ 一時停止" : "▶ 再生";
                    if (GUILayout.Button(playLabel, EditorStyles.miniButton, GUILayout.Width(76f)))
                    {
                        _engine.IsPlaying = !_engine.IsPlaying;
                    }
                    if (GUILayout.Button("⏭ +1F", EditorStyles.miniButton, GUILayout.Width(52f)))
                    {
                        _engine.IsPlaying = false;
                        _engine.Step(1f / 60f);
                    }
                    GUILayout.Label("速度", EditorStyles.miniLabel, GUILayout.Width(28f));
                    _engine.PlaybackSpeed = EditorGUILayout.Slider(_engine.PlaybackSpeed, 0.1f, 2.0f, GUILayout.Width(125f));
                }
                else
                {
                    GUILayout.Label("操作すると自動でプレビュー開始します", EditorStyles.miniLabel);
                }

                GUILayout.FlexibleSpace();

                _skipExitTime = GUILayout.Toggle(_skipExitTime, "ExitTimeスキップ", EditorStyles.miniButton, GUILayout.Width(102f));

                bool nextSimBeh = GUILayout.Toggle(_engine.SimulateBehaviours, "Behaviour実行", EditorStyles.miniButton, GUILayout.Width(96f));
                if (nextSimBeh != _engine.SimulateBehaviours)
                {
                    EnqueueAction(() => _engine.SimulateBehaviours = nextSimBeh);
                }

                if (_engine.IsPreviewing)
                {
                    if (GUILayout.Button("ステート初期化", EditorStyles.miniButton, GUILayout.Width(90f)))
                    {
                        EnqueueAction(() => _engine.ResetLayerToDefaultState(_analysis));
                    }
                    if (GUILayout.Button("パラメーター初期化", EditorStyles.miniButton, GUILayout.Width(112f)))
                    {
                        EnqueueAction(() =>
                        {
                            _engine.ResetParametersToDefault();
                            SeedIdleParameters();
                        });
                    }
                }

                if (GUILayout.Button("再読込", EditorStyles.miniButton, GUILayout.Width(54f)))
                {
                    EnqueueAction(() =>
                    {
                        RefreshAnalysis(force: true);
                        if (_engine.IsPreviewing) StartPreviewWithIdleSync();
                    });
                }

                bool nextRightPanel = GUILayout.Toggle(_showRightPanel, _showRightPanel ? "詳細 ▶" : "◀ 詳細", EditorStyles.miniButton, GUILayout.Width(64f));
                if (nextRightPanel != _showRightPanel)
                {
                    EnqueueAction(() => _showRightPanel = nextRightPanel);
                }

                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawStatusBanner()
        {
            if (string.IsNullOrEmpty(_engine.LastStatusMessage) || _engine.LastStatusType == MessageType.None)
                return;

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.HelpBox(_engine.LastStatusMessage, _engine.LastStatusType);
            if (GUILayout.Button("×", GUILayout.Width(22f), GUILayout.Height(36f)))
            {
                EnqueueAction(() => _engine.ClearStatus());
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawThreePaneBody(Rect bodyRect)
        {
            const float splitterW = 5f;
            float maxLeft = Mathf.Max(180f, bodyRect.width - (_showRightPanel ? _rightPaneWidth : 0f) - 220f);
            _leftPaneWidth = Mathf.Clamp(_leftPaneWidth, 180f, Mathf.Min(420f, maxLeft));

            if (_showRightPanel)
            {
                float maxRight = Mathf.Max(220f, bodyRect.width - _leftPaneWidth - 220f);
                _rightPaneWidth = Mathf.Clamp(_rightPaneWidth, 220f, Mathf.Min(420f, maxRight));
            }

            Rect leftRect = new Rect(bodyRect.x, bodyRect.y, _leftPaneWidth, bodyRect.height);
            Rect leftSplitterRect = new Rect(leftRect.xMax, bodyRect.y, splitterW, bodyRect.height);

            float rightTotal = _showRightPanel ? (_rightPaneWidth + splitterW) : 0f;
            float centerWidth = Mathf.Max(180f, bodyRect.width - _leftPaneWidth - splitterW - rightTotal);
            Rect centerRect = new Rect(leftSplitterRect.xMax, bodyRect.y, centerWidth, bodyRect.height);

            Rect rightSplitterRect = new Rect(centerRect.xMax, bodyRect.y, splitterW, bodyRect.height);
            Rect rightRect = new Rect(rightSplitterRect.xMax, bodyRect.y, _rightPaneWidth, bodyRect.height);

            HandlePaneSplitters(bodyRect, leftSplitterRect, rightSplitterRect);

            DrawLeftPane(leftRect);

            EditorGUI.DrawRect(leftSplitterRect, new Color(0.10f, 0.10f, 0.11f));
            EditorGUIUtility.AddCursorRect(leftSplitterRect, MouseCursor.ResizeHorizontal);

            _graphView.Draw(centerRect, _analysis, _engine, EvaluateLiveCondition, _hoveredCardTransition);

            if (_showRightPanel)
            {
                EditorGUI.DrawRect(rightSplitterRect, new Color(0.10f, 0.10f, 0.11f));
                EditorGUIUtility.AddCursorRect(rightSplitterRect, MouseCursor.ResizeHorizontal);
                DrawRightPane(rightRect);
            }
        }

        private void HandlePaneSplitters(Rect bodyRect, Rect leftSplitter, Rect rightSplitter)
        {
            Event e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0)
            {
                if (leftSplitter.Contains(e.mousePosition))
                {
                    _draggingLeftSplitter = true;
                    e.Use();
                }
                else if (_showRightPanel && rightSplitter.Contains(e.mousePosition))
                {
                    _draggingRightSplitter = true;
                    e.Use();
                }
            }
            else if (e.type == EventType.MouseDrag)
            {
                if (_draggingLeftSplitter)
                {
                    _leftPaneWidth = Mathf.Clamp(e.mousePosition.x - bodyRect.x, 180f, 420f);
                    e.Use();
                }
                else if (_draggingRightSplitter)
                {
                    _rightPaneWidth = Mathf.Clamp(bodyRect.xMax - e.mousePosition.x, 220f, 420f);
                    e.Use();
                }
            }
            else if (e.type == EventType.MouseUp)
            {
                if (_draggingLeftSplitter || _draggingRightSplitter)
                {
                    _draggingLeftSplitter = false;
                    _draggingRightSplitter = false;
                    e.Use();
                }
            }
        }

        private void DrawLeftPane(Rect leftRect)
        {
            const float vSplitH = 5f;
            float maxLayersH = Mathf.Max(80f, leftRect.height - 100f);
            float layersH = Mathf.Clamp(leftRect.height * _leftSplitRatio, Mathf.Min(120f, maxLayersH), maxLayersH);
            Rect layersRect = new Rect(leftRect.x, leftRect.y, leftRect.width, layersH);
            Rect vSplitRect = new Rect(leftRect.x, layersRect.yMax, leftRect.width, vSplitH);
            Rect paramsRect = new Rect(leftRect.x, vSplitRect.yMax, leftRect.width, Mathf.Max(80f, leftRect.yMax - vSplitRect.yMax));

            Event e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && vSplitRect.Contains(e.mousePosition))
            {
                _draggingLeftVertSplitter = true;
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && _draggingLeftVertSplitter)
            {
                _leftSplitRatio = Mathf.Clamp((e.mousePosition.y - leftRect.y) / Mathf.Max(200f, leftRect.height), 0.22f, 0.78f);
                e.Use();
            }
            else if (e.type == EventType.MouseUp && _draggingLeftVertSplitter)
            {
                _draggingLeftVertSplitter = false;
                e.Use();
            }

            GUILayout.BeginArea(layersRect);
            DrawLayersSection();
            GUILayout.EndArea();

            EditorGUI.DrawRect(vSplitRect, new Color(0.10f, 0.10f, 0.11f));
            EditorGUIUtility.AddCursorRect(vSplitRect, MouseCursor.ResizeVertical);

            GUILayout.BeginArea(paramsRect);
            DrawParametersSection();
            GUILayout.EndArea();
        }

        private void DrawLayersSection()
        {
            EditorGUILayout.BeginVertical(_cardStyle, GUILayout.ExpandHeight(true));

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Layers (" + _controller.layers.Length + ")", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            EditorGUI.BeginChangeCheck();
            _engine.SoloSelectedLayer = GUILayout.Toggle(_engine.SoloSelectedLayer, "Solo", EditorStyles.miniButton, GUILayout.Width(44f));
            if (EditorGUI.EndChangeCheck() && _engine.IsPreviewing)
            {
                _engine.ApplyLayerWeights();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            _layerSearch = EditorGUILayout.TextField(_layerSearch);
            if (!string.IsNullOrEmpty(_layerSearch) && GUILayout.Button("×", GUILayout.Width(20f)))
            {
                _layerSearch = string.Empty;
                GUI.FocusControl(null);
            }
            EditorGUILayout.EndHorizontal();

            _layerScroll = EditorGUILayout.BeginScrollView(_layerScroll, GUILayout.ExpandHeight(true));
            var layers = _controller.layers;
            string filter = _layerSearch?.Trim() ?? string.Empty;

            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (!string.IsNullOrEmpty(filter) &&
                    layer.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                bool selected = i == _selectedLayerIndex;
                bool inTrans = _engine.IsPreviewing && _engine.IsInTransition(i);
                string liveStateSuffix = string.Empty;
                if (_engine.IsPreviewing)
                {
                    var st = _engine.GetCurrentStateInfo(i);
                    var layerAnalysis = GetCachedLayerAnalysis(i);
                    var found = AnimatorLayerAnalyzer.FindStateByStateInfo(layerAnalysis, st);
                    string stateLabel = found != null ? found.name : "#" + st.shortNameHash;
                    liveStateSuffix = "\n<size=10><color=#8CE0FF>▶ " + EscapeRichText(stateLabel) + "</color></size>";
                }

                float w = _engine.GetEffectiveLayerWeight(i);
                string weightTag = i == 0 ? " [Base]" : " [W:" + w.ToString("0.##") + "]";
                string label = "#" + i + " " + EscapeRichText(layer.name) + "<size=10><color=#B0B0B0>" + weightTag + "</color></size>" + liveStateSuffix;

                Color prevColor = GUI.backgroundColor;
                if (inTrans) GUI.backgroundColor = new Color(1f, 0.88f, 0.45f);
                else if (selected) GUI.backgroundColor = new Color(0.50f, 0.78f, 1f);

                if (GUILayout.Button(label, selected ? _layerItemSelectedStyle : _layerItemStyle))
                {
                    int targetLayer = i;
                    EnqueueAction(() =>
                    {
                        _selectedLayerIndex = targetLayer;
                        _engine.SelectedLayerIndex = targetLayer;
                        RefreshAnalysis(force: false);
                        _graphView.SetLayer(_analysis);
                        if (_engine.IsPreviewing)
                        {
                            _engine.ApplyLayerWeights();
                        }
                    });
                }
                GUI.backgroundColor = prevColor;
            }

            EditorGUILayout.EndScrollView();

            if (_selectedLayerIndex == 0)
            {
                GUI.enabled = false;
                EditorGUILayout.Slider("Weight", 1f, 0f, 1f);
                GUI.enabled = true;
            }
            else
            {
                float curW = _engine.GetEffectiveLayerWeight(_selectedLayerIndex);
                EditorGUI.BeginChangeCheck();
                float nextW = EditorGUILayout.Slider("Weight", curW, 0f, 1f);
                if (EditorGUI.EndChangeCheck())
                {
                    _engine.SetLayerWeightOverride(_selectedLayerIndex, nextW);
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawParametersSection()
        {
            EditorGUILayout.BeginVertical(_cardStyle, GUILayout.ExpandHeight(true));

            var displayParams = BuildDisplayedParameterList();
            int totalParams = _controller.parameters != null ? _controller.parameters.Length : 0;
            int usedCount = _analysis != null ? _analysis.usedParameters.Count : 0;

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Parameters (" + usedCount + "/" + totalParams + ")", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            bool nextShowAll = GUILayout.Toggle(_showAllParameters, "全表示", EditorStyles.miniButton, GUILayout.Width(48f));
            if (nextShowAll != _showAllParameters)
            {
                EnqueueAction(() => _showAllParameters = nextShowAll);
            }
            if (GUILayout.Button("初期値", EditorStyles.miniButton, GUILayout.Width(48f)))
            {
                EnqueueAction(() =>
                {
                    if (_engine.IsPreviewing) _engine.ResetParametersToDefault();
                    SeedIdleParameters();
                });
            }
            EditorGUILayout.EndHorizontal();

            _paramScroll = EditorGUILayout.BeginScrollView(_paramScroll, GUILayout.ExpandHeight(true));
            if (displayParams.Count == 0)
            {
                EditorGUILayout.HelpBox("このレイヤーで使用されているパラメーターはありません。", MessageType.None);
            }
            else
            {
                foreach (var p in displayParams)
                {
                    DrawParameterRow(p);
                }
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.EndVertical();
        }

        private void DrawRightPane(Rect rightRect)
        {
            GUILayout.BeginArea(rightRect);
            _rightScroll = EditorGUILayout.BeginScrollView(_rightScroll, GUILayout.ExpandHeight(true));

            if (_analysis != null)
            {
                DrawCurrentStateCard();
                DrawGraphSelectionCard();
                DrawBehavioursCard();
                DrawTransitionsSection();
                DrawHistoryFoldout();
                DrawBehaviourLogFoldout();
            }

            EditorGUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void DrawCurrentStateCard()
        {
            EditorGUILayout.BeginVertical(_cardStyle);

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("現在のステート", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (_analysis.states.Count > 0)
            {
                if (EditorGUILayout.DropdownButton(new GUIContent("Jump..."), FocusType.Passive, EditorStyles.miniButton, GUILayout.Width(64f)))
                {
                    var menu = new GenericMenu();
                    foreach (var s in _analysis.states)
                    {
                        string menuPath = string.IsNullOrEmpty(s.subMachinePath) ? s.name : s.subMachinePath + "/" + s.name;
                        var captured = s;
                        menu.AddItem(new GUIContent(menuPath), false, () =>
                        {
                            if (EnsurePreviewStarted())
                            {
                                _engine.JumpToState(_selectedLayerIndex, captured);
                                _graphView.SelectState(captured);
                            }
                        });
                    }
                    menu.ShowAsContext();
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!_engine.IsPreviewing)
            {
                string defName = _analysis.defaultState != null ? _analysis.defaultState.name : "(なし)";
                EditorGUILayout.LabelField("初期ステート: " + defName, EditorStyles.miniLabel);
                EditorGUILayout.EndVertical();
                return;
            }

            var curInfo = _engine.GetCurrentStateInfo(_selectedLayerIndex);
            var curEntry = AnimatorLayerAnalyzer.FindStateByStateInfo(_analysis, curInfo);
            string curName = curEntry != null ? curEntry.name : "(Unknown #" + curInfo.shortNameHash + ")";
            string motionName = curEntry != null && curEntry.effectiveMotion != null ? curEntry.effectiveMotion.name : "(Motion なし)";

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(curName, EditorStyles.largeLabel);
            GUILayout.FlexibleSpace();
            if (curEntry != null && curEntry.state != null && GUILayout.Button("選択", EditorStyles.miniButton, GUILayout.Width(44f)))
            {
                Selection.activeObject = curEntry.state;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.LabelField(motionName + " (" + curInfo.length.ToString("0.00") + "s)", EditorStyles.miniLabel);

            float normMod = curInfo.normalizedTime >= 0f ? curInfo.normalizedTime % 1f : 0f;
            Rect r = GUILayoutUtility.GetRect(16f, 16f, GUILayout.ExpandWidth(true));
            EditorGUI.ProgressBar(r, normMod, curInfo.normalizedTime.ToString("0.00") + (curInfo.loop ? " (Loop)" : ""));

            if (_engine.IsInTransition(_selectedLayerIndex))
            {
                var nextInfo = _engine.GetNextStateInfo(_selectedLayerIndex);
                var nextEntry = AnimatorLayerAnalyzer.FindStateByStateInfo(_analysis, nextInfo);
                var trInfo = _engine.GetTransitionInfo(_selectedLayerIndex);
                string nextName = nextEntry != null ? nextEntry.name : "(Next)";

                EditorGUILayout.Space(3f);
                Rect trRect = GUILayoutUtility.GetRect(16f, 16f, GUILayout.ExpandWidth(true));
                EditorGUI.ProgressBar(trRect, trInfo.normalizedTime, "▶ " + nextName + " (" + Mathf.RoundToInt(trInfo.normalizedTime * 100f) + "%)");
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawGraphSelectionCard()
        {
            if (_graphView.SelectedEdgeTransitions.Count > 0)
            {
                EditorGUILayout.BeginVertical(_cardStyle);
                GUILayout.Label("グラフで選択中の矢印 (" + _graphView.SelectedEdgeTransitions.Count + ")", EditorStyles.boldLabel);
                foreach (var tr in _graphView.SelectedEdgeTransitions)
                {
                    DrawTransitionRow(tr, showSource: true);
                }
                EditorGUILayout.EndVertical();
            }
            else if (_graphView.SelectedState != null)
            {
                var sel = _graphView.SelectedState;
                EditorGUILayout.BeginVertical(_cardStyle);
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("選択ステート: " + sel.name, EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Jump", EditorStyles.miniButton, GUILayout.Width(50f)))
                {
                    var targetState = sel;
                    EnqueueAction(() =>
                    {
                        if (EnsurePreviewStarted()) _engine.JumpToState(_selectedLayerIndex, targetState);
                    });
                }
                EditorGUILayout.EndHorizontal();

                if (sel.outgoingTransitions.Count == 0)
                {
                    EditorGUILayout.LabelField("出力トランジションなし", EditorStyles.miniLabel);
                }
                else
                {
                    foreach (var tr in sel.outgoingTransitions)
                    {
                        DrawTransitionRow(tr, showSource: false);
                    }
                }
                EditorGUILayout.EndVertical();
            }
        }

        private void DrawTransitionsSection()
        {
            EditorGUILayout.BeginVertical(_cardStyle);
            GUILayout.Label("トランジション遷移", EditorStyles.boldLabel);

            StateEntry activeState = null;
            if (_engine.IsPreviewing)
            {
                activeState = AnimatorLayerAnalyzer.FindStateByStateInfo(_analysis, _engine.GetCurrentStateInfo(_selectedLayerIndex));
            }
            else if (_analysis.defaultState != null)
            {
                activeState = _analysis.states.FirstOrDefault(s => s.state == _analysis.defaultState);
            }

            if (activeState != null)
            {
                GUILayout.Label(activeState.name + " からの遷移 [" + activeState.outgoingTransitions.Count + "]", _miniBoldStyle);
                if (activeState.outgoingTransitions.Count == 0)
                {
                    EditorGUILayout.LabelField("出力トランジションがありません。", EditorStyles.miniLabel);
                }
                else
                {
                    foreach (var tr in activeState.outgoingTransitions)
                    {
                        DrawTransitionRow(tr, showSource: false);
                    }
                }
            }

            if (_analysis.anyStateTransitions.Count > 0)
            {
                EditorGUILayout.Space(4f);
                GUILayout.Label("Any State からの遷移 [" + _analysis.anyStateTransitions.Count + "]", _miniBoldStyle);
                foreach (var tr in _analysis.anyStateTransitions)
                {
                    DrawTransitionRow(tr, showSource: false);
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawTransitionRow(TransitionEntry tr, bool showSource)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            string prefix = showSource ? tr.sourceLabel + " → " : (tr.isAnyState ? "[Any] → " : "→ ");
            GUILayout.Label(prefix + tr.destinationLabel, EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();

            GUI.enabled = !tr.isMuted;
            Color btnPrev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.42f, 0.85f, 0.96f);
            if (GUILayout.Button("遷移", GUILayout.Width(50f), GUILayout.Height(18f)))
            {
                var capturedTr = tr;
                EnqueueAction(() =>
                {
                    if (EnsurePreviewStarted())
                    {
                        _engine.TriggerTransition(capturedTr, _analysis, _skipExitTime, out _);
                    }
                });
            }
            GUI.backgroundColor = btnPrev;
            GUI.enabled = true;
            EditorGUILayout.EndHorizontal();

            string meta = "Dur:" + tr.duration.ToString("0.##") + (tr.hasFixedDuration ? "s" : "%");
            if (tr.hasExitTime) meta = "Exit:" + tr.exitTime.ToString("0.##") + "  " + meta;
            if (tr.isMuted) meta += "  [MUTE]";
            if (tr.isSolo) meta += "  [SOLO]";
            EditorGUILayout.LabelField(meta, EditorStyles.miniLabel);

            if (tr.conditions != null && tr.conditions.Length > 0)
            {
                foreach (var cond in tr.conditions)
                {
                    var pType = GetParameterType(cond.parameter);
                    bool satisfied = EvaluateLiveCondition(cond, pType);
                    string condText = AnimatorLayerAnalyzer.FormatCondition(cond, pType);

                    EditorGUILayout.BeginHorizontal();
                    Color prev = GUI.contentColor;
                    GUI.contentColor = satisfied ? new Color(0.40f, 0.95f, 0.50f) : new Color(0.76f, 0.76f, 0.76f);
                    GUILayout.Label((satisfied ? "✓ " : "○ ") + condText, EditorStyles.miniLabel);
                    GUI.contentColor = prev;
                    EditorGUILayout.EndHorizontal();
                }
            }

            EditorGUILayout.EndVertical();

            Rect cardRect = GUILayoutUtility.GetLastRect();
            if (Event.current.type == EventType.Repaint && cardRect.Contains(Event.current.mousePosition))
            {
                _nextHoveredCardTransition = tr;
            }
        }

        private void DrawHistoryFoldout()
        {
            EditorGUILayout.BeginVertical(_cardStyle);
            EditorGUILayout.BeginHorizontal();
            bool nextHist = EditorGUILayout.Foldout(_showHistoryFoldout, "遷移履歴 (" + _engine.History.Count + ")", true);
            if (nextHist != _showHistoryFoldout)
            {
                EnqueueAction(() => _showHistoryFoldout = nextHist);
            }
            GUILayout.FlexibleSpace();
            if (_engine.History.Count > 0 && GUILayout.Button("クリア", EditorStyles.miniButton, GUILayout.Width(48f)))
            {
                EnqueueAction(() => _engine.ClearHistory());
            }
            EditorGUILayout.EndHorizontal();

            if (_showHistoryFoldout)
            {
                if (_engine.History.Count == 0)
                {
                    EditorGUILayout.LabelField("まだ遷移履歴はありません。", EditorStyles.miniLabel);
                }
                else
                {
                    foreach (var h in _engine.History)
                    {
                        EditorGUILayout.LabelField("[" + h.timestamp + "] L" + h.layerIndex + ": " + h.fromState + " → " + h.toState, EditorStyles.miniLabel);
                    }
                }
            }
            EditorGUILayout.EndVertical();
        }

        private void DrawBehavioursCard()
        {
            StateEntry targetState = _graphView.SelectedState;
            if (targetState == null)
            {
                if (_engine.IsPreviewing)
                {
                    targetState = AnimatorLayerAnalyzer.FindStateByStateInfo(_analysis, _engine.GetCurrentStateInfo(_selectedLayerIndex));
                }
                else if (_analysis.defaultState != null)
                {
                    targetState = _analysis.states.FirstOrDefault(s => s.state == _analysis.defaultState);
                }
            }

            StateMachineBehaviour[] stateBehaviours = targetState != null && targetState.behaviours != null
                ? targetState.behaviours
                : Array.Empty<StateMachineBehaviour>();

            AnimatorStateMachine ownerSm = _graphView.SelectedSubMachine ?? (targetState != null ? targetState.ownerStateMachine : null);
            StateMachineBehaviour[] smBehaviours = Array.Empty<StateMachineBehaviour>();
            if (ownerSm != null && _analysis.machineBehaviours.TryGetValue(ownerSm, out var foundSmBeh) && foundSmBeh != null)
            {
                smBehaviours = foundSmBeh;
            }

            bool hasAnyBehaviours = stateBehaviours.Length > 0 || smBehaviours.Length > 0;
            bool hasSimState = _engine.BehaviourSimulator.HasSimulatedVrcState;

            EditorGUILayout.BeginVertical(_cardStyle);
            EditorGUILayout.BeginHorizontal();
            string headerTitle = targetState != null ? "ビヘイビア: " + targetState.name : "ビヘイビア (SMB)";
            GUILayout.Label(headerTitle, EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            bool nextCustom = GUILayout.Toggle(_engine.InvokeCustomBehaviours, "カスタムSMB", EditorStyles.miniButton, GUILayout.Width(82f));
            if (nextCustom != _engine.InvokeCustomBehaviours)
            {
                EnqueueAction(() => _engine.InvokeCustomBehaviours = nextCustom);
            }
            EditorGUILayout.EndHorizontal();

            if (!hasAnyBehaviours)
            {
                EditorGUILayout.LabelField("StateMachineBehaviour なし", EditorStyles.miniLabel);
            }
            else
            {
                foreach (var smb in stateBehaviours)
                {
                    DrawBehaviourItem(smb, targetState, isStateMachine: false);
                }
                if (smBehaviours.Length > 0 && ownerSm != null)
                {
                    GUILayout.Label("Sub-SM (" + ownerSm.name + "):", _miniBoldStyle);
                    foreach (var smb in smBehaviours)
                    {
                        DrawBehaviourItem(smb, targetState, isStateMachine: true);
                    }
                }
            }

            if (hasSimState)
            {
                DrawSimulatedVrcStateBox();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawBehaviourItem(StateMachineBehaviour smb, StateEntry targetState, bool isStateMachine)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.56f, 0.36f, 0.84f);
            GUILayout.Box(isStateMachine ? "SM" : "SMB", _badgeStyle, GUILayout.Width(32f), GUILayout.Height(17f));
            GUI.backgroundColor = prevBg;

            string typeName = smb != null ? smb.GetType().Name : "(Missing Script)";
            GUILayout.Label(typeName, EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();

            GUI.enabled = smb != null;
            Color runPrev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.68f, 0.54f, 0.96f);
            if (GUILayout.Button("実行", EditorStyles.miniButton, GUILayout.Width(46f), GUILayout.Height(17f)))
            {
                var capturedSmb = smb;
                var capturedState = targetState;
                int capturedLayer = _selectedLayerIndex;
                EnqueueAction(() =>
                {
                    if (EnsurePreviewStarted())
                    {
                        _engine.ManualExecuteBehaviour(capturedSmb, capturedLayer, capturedState);
                    }
                });
            }
            GUI.backgroundColor = runPrev;
            GUI.enabled = true;
            EditorGUILayout.EndHorizontal();

            var lines = AnimatorBehaviourSimulator.DescribeBehaviour(smb);
            foreach (var line in lines)
            {
                EditorGUILayout.LabelField("  " + line, EditorStyles.miniLabel);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSimulatedVrcStateBox()
        {
            var sim = _engine.BehaviourSimulator;
            EditorGUILayout.Space(3f);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label("VRC シミュレーション状態", _miniBoldStyle);

            if (sim.LocomotionDisabled.HasValue)
            {
                EditorGUILayout.LabelField("Locomotion: " + (sim.LocomotionDisabled.Value ? "Disabled" : "Enabled"), EditorStyles.miniLabel);
            }
            if (sim.TempPoseSpaceEntered.HasValue)
            {
                EditorGUILayout.LabelField("PoseSpace: " + (sim.TempPoseSpaceEntered.Value ? "Entered" : "Exited"), EditorStyles.miniLabel);
            }
            if (sim.ActiveLayerBlends.Count > 0)
            {
                foreach (var kvp in sim.ActiveLayerBlends)
                {
                    EditorGUILayout.LabelField("Blend L#" + kvp.Key + " → " + kvp.Value.goalWeight.ToString("0.##"), EditorStyles.miniLabel);
                }
            }
            if (sim.PlayableLayerWeights.Count > 0)
            {
                var parts = sim.PlayableLayerWeights.Select(kvp => kvp.Key + ":" + kvp.Value.ToString("0.##"));
                EditorGUILayout.LabelField("Playable: " + string.Join(", ", parts), EditorStyles.miniLabel);
            }
            if (sim.TrackingStates.Count > 0)
            {
                var parts = sim.TrackingStates.Select(kvp => kvp.Key + "=" + kvp.Value);
                EditorGUILayout.LabelField("Tracking: " + string.Join(", ", parts), EditorStyles.miniLabel);
            }
            EditorGUILayout.EndVertical();
        }

        private void DrawBehaviourLogFoldout()
        {
            var logs = _engine.BehaviourSimulator.Logs;
            EditorGUILayout.BeginVertical(_cardStyle);
            EditorGUILayout.BeginHorizontal();
            bool nextLog = EditorGUILayout.Foldout(_showBehaviourLogFoldout, "ビヘイビア実行ログ (" + logs.Count + ")", true);
            if (nextLog != _showBehaviourLogFoldout)
            {
                EnqueueAction(() => _showBehaviourLogFoldout = nextLog);
            }
            GUILayout.FlexibleSpace();
            if (logs.Count > 0 && GUILayout.Button("クリア", EditorStyles.miniButton, GUILayout.Width(48f)))
            {
                EnqueueAction(() => _engine.BehaviourSimulator.ClearLogs());
            }
            EditorGUILayout.EndHorizontal();

            if (_showBehaviourLogFoldout)
            {
                if (logs.Count == 0)
                {
                    EditorGUILayout.LabelField("まだ実行ログはありません。", EditorStyles.miniLabel);
                }
                else
                {
                    foreach (var l in logs)
                    {
                        Color prev = GUI.contentColor;
                        if (l.isError) GUI.contentColor = new Color(1f, 0.45f, 0.45f);
                        EditorGUILayout.LabelField(
                            "[" + l.timestamp + "] L" + l.layerIndex + " " + l.stateName + ": " + l.behaviourType + " — " + l.detail,
                            EditorStyles.miniLabel);
                        GUI.contentColor = prev;
                    }
                }
            }
            EditorGUILayout.EndVertical();
        }

        private List<LayerParameterInfo> BuildDisplayedParameterList()
        {
            if (_analysis == null) return new List<LayerParameterInfo>();
            if (!_showAllParameters) return _analysis.usedParameters;

            var list = new List<LayerParameterInfo>(_analysis.usedParameters);
            var existing = new HashSet<string>(_analysis.usedParameters.Select(x => x.name));
            if (_controller.parameters != null)
            {
                foreach (var p in _controller.parameters)
                {
                    if (p == null || string.IsNullOrEmpty(p.name) || existing.Contains(p.name)) continue;
                    list.Add(new LayerParameterInfo
                    {
                        name = p.name,
                        existsInController = true,
                        type = p.type,
                        defaultFloat = p.defaultFloat,
                        defaultInt = p.defaultInt,
                        defaultBool = p.defaultBool,
                        usage = ParameterUsageFlags.None
                    });
                }
            }
            return list;
        }

        private void DrawParameterRow(LayerParameterInfo p)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            DrawTypeBadge(p.type);
            GUILayout.Label(new GUIContent(p.name, FormatUsage(p.usage)), EditorStyles.boldLabel, GUILayout.MinWidth(70f));

            if (!p.existsInController)
            {
                Color prev = GUI.contentColor;
                GUI.contentColor = new Color(1f, 0.45f, 0.45f);
                GUILayout.Label("未定義", _miniBoldStyle);
                GUI.contentColor = prev;
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();
                return;
            }

            switch (p.type)
            {
                case AnimatorControllerParameterType.Bool:
                    bool bVal = GetDisplayBool(p.name, p.defaultBool);
                    Color bPrev = GUI.backgroundColor;
                    GUI.backgroundColor = bVal ? new Color(0.45f, 0.90f, 0.55f) : new Color(0.75f, 0.75f, 0.75f);
                    if (GUILayout.Button(bVal ? "ON" : "OFF", GUILayout.Width(54f), GUILayout.Height(18f)))
                    {
                        bool next = !bVal;
                        string paramName = p.name;
                        EnqueueAction(() =>
                        {
                            _idleBoolValues[paramName] = next;
                            if (EnsurePreviewStarted()) _engine.SetBool(paramName, next);
                        });
                    }
                    GUI.backgroundColor = bPrev;
                    break;

                case AnimatorControllerParameterType.Float:
                    float fVal = GetDisplayFloat(p.name, p.defaultFloat);
                    GetFloatSliderBounds(p, fVal, out float minF, out float maxF);
                    EditorGUI.BeginChangeCheck();
                    float nextF = EditorGUILayout.Slider(fVal, minF, maxF, GUILayout.MinWidth(90f));
                    if (EditorGUI.EndChangeCheck())
                    {
                        string paramName = p.name;
                        if (_engine.IsPreviewing)
                        {
                            _idleFloatValues[paramName] = nextF;
                            _engine.SetFloat(paramName, nextF);
                        }
                        else
                        {
                            EnqueueAction(() =>
                            {
                                _idleFloatValues[paramName] = nextF;
                                if (EnsurePreviewStarted()) _engine.SetFloat(paramName, nextF);
                            });
                        }
                    }
                    break;

                case AnimatorControllerParameterType.Int:
                    int iVal = GetDisplayInt(p.name, p.defaultInt);
                    if (GUILayout.Button("-", EditorStyles.miniButton, GUILayout.Width(20f)))
                    {
                        int nextI = iVal - 1;
                        string paramName = p.name;
                        EnqueueAction(() =>
                        {
                            _idleIntValues[paramName] = nextI;
                            if (EnsurePreviewStarted()) _engine.SetInteger(paramName, nextI);
                        });
                    }
                    EditorGUI.BeginChangeCheck();
                    int typedI = EditorGUILayout.IntField(iVal, GUILayout.Width(42f));
                    if (EditorGUI.EndChangeCheck())
                    {
                        string paramName = p.name;
                        if (_engine.IsPreviewing)
                        {
                            _idleIntValues[paramName] = typedI;
                            _engine.SetInteger(paramName, typedI);
                        }
                        else
                        {
                            EnqueueAction(() =>
                            {
                                _idleIntValues[paramName] = typedI;
                                if (EnsurePreviewStarted()) _engine.SetInteger(paramName, typedI);
                            });
                        }
                    }
                    if (GUILayout.Button("+", EditorStyles.miniButton, GUILayout.Width(20f)))
                    {
                        int nextI = iVal + 1;
                        string paramName = p.name;
                        EnqueueAction(() =>
                        {
                            _idleIntValues[paramName] = nextI;
                            if (EnsurePreviewStarted()) _engine.SetInteger(paramName, nextI);
                        });
                    }
                    break;

                case AnimatorControllerParameterType.Trigger:
                    bool pending = _engine.IsPreviewing && _engine.IsTriggerPending(p.name);
                    Color tPrev = GUI.backgroundColor;
                    GUI.backgroundColor = pending ? new Color(1f, 0.85f, 0.4f) : new Color(0.55f, 0.85f, 1f);
                    if (GUILayout.Button(pending ? "発火中" : "発火", GUILayout.Width(64f), GUILayout.Height(18f)))
                    {
                        string paramName = p.name;
                        EnqueueAction(() =>
                        {
                            if (EnsurePreviewStarted()) _engine.SetTrigger(paramName);
                        });
                    }
                    GUI.backgroundColor = tPrev;
                    if (pending && GUILayout.Button("×", EditorStyles.miniButton, GUILayout.Width(20f), GUILayout.Height(18f)))
                    {
                        string paramName = p.name;
                        EnqueueAction(() => _engine.ResetTrigger(paramName));
                    }
                    break;
            }

            EditorGUILayout.EndHorizontal();

            if (p.type == AnimatorControllerParameterType.Int && p.intThresholds.Count > 0)
            {
                DrawIntPresetPills(p);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawIntPresetPills(LayerParameterInfo p)
        {
            int curVal = GetDisplayInt(p.name, p.defaultInt);
            int maxPills = Mathf.Min(p.intThresholds.Count, 12);

            EditorGUILayout.BeginHorizontal();
            for (int i = 0; i < maxPills; i++)
            {
                int val = p.intThresholds[i];
                Color prev = GUI.backgroundColor;
                if (curVal == val) GUI.backgroundColor = new Color(0.45f, 0.85f, 1f);
                if (GUILayout.Button(val.ToString(), EditorStyles.miniButton, GUILayout.MinWidth(22f), GUILayout.Height(16f)))
                {
                    int targetVal = val;
                    string paramName = p.name;
                    EnqueueAction(() =>
                    {
                        _idleIntValues[paramName] = targetVal;
                        if (EnsurePreviewStarted()) _engine.SetInteger(paramName, targetVal);
                    });
                }
                GUI.backgroundColor = prev;
            }
            if (p.intThresholds.Count > maxPills)
            {
                GUILayout.Label("+" + (p.intThresholds.Count - maxPills), EditorStyles.miniLabel);
            }
            GUILayout.FlexibleSpace();
            EditorGUILayout.EndHorizontal();
        }

        private void DrawTypeBadge(AnimatorControllerParameterType type)
        {
            string label;
            Color bg;
            switch (type)
            {
                case AnimatorControllerParameterType.Bool:
                    label = "B";
                    bg = new Color(0.35f, 0.75f, 0.45f);
                    break;
                case AnimatorControllerParameterType.Int:
                    label = "I";
                    bg = new Color(0.35f, 0.65f, 0.95f);
                    break;
                case AnimatorControllerParameterType.Float:
                    label = "F";
                    bg = new Color(0.90f, 0.65f, 0.30f);
                    break;
                case AnimatorControllerParameterType.Trigger:
                    label = "T";
                    bg = new Color(0.85f, 0.45f, 0.85f);
                    break;
                default:
                    label = "?";
                    bg = Color.gray;
                    break;
            }

            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = bg;
            GUILayout.Box(label, _badgeStyle, GUILayout.Width(20f), GUILayout.Height(17f));
            GUI.backgroundColor = prev;
        }

        private void HandleGraphTriggerTransition(TransitionEntry tr)
        {
            if (tr == null || _analysis == null) return;
            if (EnsurePreviewStarted())
            {
                _engine.TriggerTransition(tr, _analysis, _skipExitTime, out _);
            }
        }

        private void HandleGraphJumpToState(StateEntry stateEntry)
        {
            if (stateEntry == null) return;
            if (EnsurePreviewStarted())
            {
                _engine.JumpToState(_selectedLayerIndex, stateEntry);
            }
        }

        private void SelectController(AnimatorController controller)
        {
            _controller = controller;
            _selectedLayerIndex = 0;
            _engine.SelectedLayerIndex = 0;
            _layerAnalysisCache.Clear();
            _cachedForController = controller;
            SeedIdleParameters();
        }

        private void TryAutoPopulateFromSelection(bool onlyIfEmpty)
        {
            if (onlyIfEmpty && (_targetAnimator != null || _controller != null)) return;

            var go = Selection.activeGameObject;
            if (go != null)
            {
                var anim = go.GetComponentInParent<Animator>() ?? go.GetComponentInChildren<Animator>(true);
                if (anim != null)
                {
                    _targetAnimator = anim;
                    if (anim.runtimeAnimatorController is AnimatorController ac)
                    {
                        SelectController(ac);
                    }
                    RefreshVrcLayers(force: true);
                    if (_controller == null && _vrcLayers.Count > 0)
                    {
                        SelectController(_vrcLayers[0].controller);
                    }
                    return;
                }
            }

            if (Selection.activeObject is AnimatorController selectedCtrl)
            {
                SelectController(selectedCtrl);
            }
        }

        private void RefreshVrcLayers(bool force)
        {
            Animator current = _targetAnimator;
            if (!force && _vrcLayersCachedFor == current) return;

            _vrcLayersCachedFor = current;
            _vrcLayers = current != null
                ? VrcAvatarHelper.GetAvatarPlayableControllers(current.gameObject)
                : new List<VrcAvatarHelper.PlayableLayerItem>();
        }

        private LayerAnalysisResult GetCachedLayerAnalysis(int layerIndex)
        {
            if (_controller == null) return null;
            if (_cachedForController != _controller)
            {
                _layerAnalysisCache.Clear();
                _cachedForController = _controller;
            }
            if (!_layerAnalysisCache.TryGetValue(layerIndex, out var res))
            {
                res = AnimatorLayerAnalyzer.Analyze(_controller, layerIndex);
                _layerAnalysisCache[layerIndex] = res;
            }
            return res;
        }

        private void RefreshAnalysis(bool force)
        {
            if (_controller == null)
            {
                _analysis = null;
                _layerAnalysisCache.Clear();
                _graphView.SetLayer(null);
                return;
            }

            if (force)
            {
                _layerAnalysisCache.Clear();
                _cachedForController = _controller;
            }

            var nextAnalysis = GetCachedLayerAnalysis(_selectedLayerIndex);
            bool changed = nextAnalysis != _analysis;
            _analysis = nextAnalysis;
            if (force || changed)
            {
                _graphView.SetLayer(_analysis);
            }
        }

        private void SeedIdleParameters()
        {
            _idleFloatValues.Clear();
            _idleIntValues.Clear();
            _idleBoolValues.Clear();
            if (_controller == null || _controller.parameters == null) return;

            foreach (var p in _controller.parameters)
            {
                if (p == null) continue;
                switch (p.type)
                {
                    case AnimatorControllerParameterType.Float: _idleFloatValues[p.name] = p.defaultFloat; break;
                    case AnimatorControllerParameterType.Int: _idleIntValues[p.name] = p.defaultInt; break;
                    case AnimatorControllerParameterType.Bool: _idleBoolValues[p.name] = p.defaultBool; break;
                }
            }
        }

        private bool StartPreviewWithIdleSync()
        {
            if (!_engine.StartPreview(_controller, _targetAnimator, out _)) return false;
            _engine.SelectedLayerIndex = _selectedLayerIndex;
            _engine.ApplyLayerWeights();

            foreach (var kvp in _idleFloatValues) _engine.SetFloat(kvp.Key, kvp.Value);
            foreach (var kvp in _idleIntValues) _engine.SetInteger(kvp.Key, kvp.Value);
            foreach (var kvp in _idleBoolValues) _engine.SetBool(kvp.Key, kvp.Value);
            return true;
        }

        private bool EnsurePreviewStarted()
        {
            if (_engine.IsPreviewing) return true;
            return StartPreviewWithIdleSync();
        }

        private float GetDisplayFloat(string name, float defaultVal)
        {
            if (_engine.IsPreviewing) return _engine.GetFloat(name);
            return _idleFloatValues.TryGetValue(name, out var v) ? v : defaultVal;
        }

        private int GetDisplayInt(string name, int defaultVal)
        {
            if (_engine.IsPreviewing) return _engine.GetInteger(name);
            return _idleIntValues.TryGetValue(name, out var v) ? v : defaultVal;
        }

        private bool GetDisplayBool(string name, bool defaultVal)
        {
            if (_engine.IsPreviewing) return _engine.GetBool(name);
            return _idleBoolValues.TryGetValue(name, out var v) ? v : defaultVal;
        }

        private static void GetFloatSliderBounds(LayerParameterInfo p, float currentVal, out float min, out float max)
        {
            if (p.floatThresholds.Count > 0)
            {
                min = Mathf.Min(0f, p.floatThresholds[0]);
                max = Mathf.Max(1f, p.floatThresholds[p.floatThresholds.Count - 1]);
                float span = Mathf.Max(1f, max - min);
                min -= span * 0.1f;
                max += span * 0.1f;
            }
            else
            {
                min = 0f;
                max = 1f;
            }

            if (currentVal < min) min = currentVal;
            if (currentVal > max) max = currentVal;
        }

        private AnimatorControllerParameterType? GetParameterType(string name)
        {
            if (_controller == null || _controller.parameters == null || string.IsNullOrEmpty(name)) return null;
            foreach (var p in _controller.parameters)
            {
                if (p != null && p.name == name) return p.type;
            }
            return null;
        }

        private bool EvaluateLiveCondition(AnimatorCondition cond)
        {
            return EvaluateLiveCondition(cond, GetParameterType(cond.parameter));
        }

        private bool EvaluateLiveCondition(AnimatorCondition cond, AnimatorControllerParameterType? pType)
        {
            if (!pType.HasValue) return false;
            switch (pType.Value)
            {
                case AnimatorControllerParameterType.Bool:
                    return AnimatorLayerAnalyzer.EvaluateCondition(cond, pType.Value, 0f, 0, GetDisplayBool(cond.parameter, false));
                case AnimatorControllerParameterType.Int:
                    return AnimatorLayerAnalyzer.EvaluateCondition(cond, pType.Value, 0f, GetDisplayInt(cond.parameter, 0), false);
                case AnimatorControllerParameterType.Float:
                    return AnimatorLayerAnalyzer.EvaluateCondition(cond, pType.Value, GetDisplayFloat(cond.parameter, 0f), 0, false);
                case AnimatorControllerParameterType.Trigger:
                    return _engine.IsPreviewing && _engine.IsTriggerPending(cond.parameter);
                default:
                    return false;
            }
        }

        private static string FormatUsage(ParameterUsageFlags flags)
        {
            if (flags == ParameterUsageFlags.None) return "未使用";
            var parts = new List<string>(4);
            if ((flags & ParameterUsageFlags.Transition) != 0) parts.Add("遷移");
            if ((flags & ParameterUsageFlags.BlendTree) != 0) parts.Add("Blend");
            if ((flags & ParameterUsageFlags.StateParam) != 0) parts.Add("State");
            if ((flags & ParameterUsageFlags.Behaviour) != 0) parts.Add("SMB");
            return string.Join("/", parts);
        }

        private static string EscapeRichText(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Replace("<", "<\u200B").Replace(">", "\u200B>");
        }
    }
}
