using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace Mitsuki.AnimTester.Editor
{
    internal sealed class AnimatorGraphView
    {
        private enum VisualNodeKind
        {
            Entry,
            AnyState,
            Exit,
            UpParent,
            State,
            SubMachine
        }

        private sealed class VisualNode
        {
            public string key;
            public VisualNodeKind kind;
            public string title;
            public string subtitle;
            public Vector2 worldPos;
            public Vector2 worldSize;
            public StateEntry stateEntry;
            public AnimatorStateMachine subMachine;
            public bool isDefaultState;
            public Rect screenRect;
        }

        private sealed class VisualEdgeBundle
        {
            public string key;
            public VisualNode source;
            public VisualNode dest;
            public bool isImplicitEntry;
            public bool isSelfLoop;
            public readonly List<TransitionEntry> transitions = new List<TransitionEntry>();
            public Vector2 startScreen;
            public Vector2 endScreen;
            public Vector2[] loopPoints;
            public Vector2 midScreen;
        }

        private const float NodeWidth = 176f;
        private const float StateNodeHeight = 44f;
        private const float SpecialNodeWidth = 156f;
        private const float SpecialNodeHeight = 34f;
        private const float SubSmNodeWidth = 186f;
        private const float SubSmNodeHeight = 46f;
        private const float MinZoom = 0.35f;
        private const float MaxZoom = 1.6f;

        public AnimatorStateMachine CurrentMachine { get; private set; }
        public readonly List<AnimatorStateMachine> BreadcrumbPath = new List<AnimatorStateMachine>();
        public bool ClickArrowToTransition { get; set; } = true;
        public StateEntry SelectedState { get; private set; }
        public AnimatorStateMachine SelectedSubMachine { get; private set; }
        public readonly List<TransitionEntry> SelectedEdgeTransitions = new List<TransitionEntry>();
        public TransitionEntry HoveredTransitionFromGraph { get; private set; }

        public event Action<TransitionEntry> OnTriggerTransition;
        public event Action<StateEntry> OnJumpToState;
        public event Action<AnimatorState> OnSelectStateAsset;
        public Action<Action> OnDeferMutation { get; set; }
        public event Action OnSelectionChanged;
        public event Action OnRequestRepaint;

        private void DeferOrRun(Action action)
        {
            if (action == null) return;
            if (OnDeferMutation != null) OnDeferMutation(action);
            else action();
        }

        private Vector2 _panOffset;
        private float _zoom = 1f;
        private bool _needsAutoFit = true;
        private bool _isPanning;
        private bool _panMoved;
        private Vector2 _panStartMouse;
        private string _selectedEdgeKey;
        private string _hoveredEdgeKey;
        private Rect _lastCanvasRect;

        private readonly List<VisualNode> _nodes = new List<VisualNode>();
        private readonly List<VisualEdgeBundle> _bundles = new List<VisualEdgeBundle>();
        private readonly Dictionary<string, VisualNode> _nodeByKey = new Dictionary<string, VisualNode>();

        private GUIStyle _nodeTitleStyle;
        private GUIStyle _nodeSubStyle;
        private GUIStyle _badgeTextStyle;
        private GUIStyle _hudTitleStyle;
        private GUIStyle _hudLineStyle;

        public void SetLayer(LayerAnalysisResult analysis)
        {
            BreadcrumbPath.Clear();
            CurrentMachine = analysis != null ? analysis.rootStateMachine : null;
            if (CurrentMachine != null)
            {
                BreadcrumbPath.Add(CurrentMachine);
            }
            SelectedState = null;
            SelectedSubMachine = null;
            SelectedEdgeTransitions.Clear();
            _selectedEdgeKey = null;
            _hoveredEdgeKey = null;
            HoveredTransitionFromGraph = null;
            _needsAutoFit = true;
        }

        public void EnterSubStateMachine(AnimatorStateMachine subSm)
        {
            if (subSm == null || subSm == CurrentMachine) return;
            int existingIdx = BreadcrumbPath.IndexOf(subSm);
            if (existingIdx >= 0)
            {
                BreadcrumbPath.RemoveRange(existingIdx + 1, BreadcrumbPath.Count - existingIdx - 1);
            }
            else
            {
                BreadcrumbPath.Add(subSm);
            }
            CurrentMachine = subSm;
            SelectedState = null;
            SelectedSubMachine = null;
            SelectedEdgeTransitions.Clear();
            _selectedEdgeKey = null;
            _hoveredEdgeKey = null;
            _needsAutoFit = true;
            OnSelectionChanged?.Invoke();
        }

        public void NavigateToBreadcrumb(int index)
        {
            if (index < 0 || index >= BreadcrumbPath.Count) return;
            BreadcrumbPath.RemoveRange(index + 1, BreadcrumbPath.Count - index - 1);
            CurrentMachine = BreadcrumbPath[index];
            SelectedState = null;
            SelectedSubMachine = null;
            SelectedEdgeTransitions.Clear();
            _selectedEdgeKey = null;
            _hoveredEdgeKey = null;
            _needsAutoFit = true;
            OnSelectionChanged?.Invoke();
        }

        public void SelectState(StateEntry stateEntry)
        {
            SelectedState = stateEntry;
            SelectedSubMachine = null;
            SelectedEdgeTransitions.Clear();
            _selectedEdgeKey = null;
            if (stateEntry != null && stateEntry.ownerStateMachine != null && stateEntry.ownerStateMachine != CurrentMachine)
            {
                RebuildBreadcrumbsTo(stateEntry.ownerStateMachine);
            }
            OnSelectionChanged?.Invoke();
        }

        private void RebuildBreadcrumbsTo(AnimatorStateMachine targetSm)
        {
            if (BreadcrumbPath.Count == 0 || targetSm == null) return;
            var root = BreadcrumbPath[0];
            if (root == targetSm)
            {
                NavigateToBreadcrumb(0);
                return;
            }
            var chain = new List<AnimatorStateMachine>();
            if (FindMachineChain(root, targetSm, chain, new HashSet<AnimatorStateMachine>()))
            {
                BreadcrumbPath.Clear();
                BreadcrumbPath.AddRange(chain);
                CurrentMachine = targetSm;
                _needsAutoFit = true;
            }
        }

        private static bool FindMachineChain(
            AnimatorStateMachine current,
            AnimatorStateMachine target,
            List<AnimatorStateMachine> chain,
            HashSet<AnimatorStateMachine> visited)
        {
            if (current == null || !visited.Add(current)) return false;
            chain.Add(current);
            if (current == target) return true;
            foreach (var child in current.stateMachines)
            {
                if (FindMachineChain(child.stateMachine, target, chain, visited)) return true;
            }
            chain.RemoveAt(chain.Count - 1);
            return false;
        }

        public void FitToView(Rect canvasRect, LayerAnalysisResult analysis)
        {
            if (canvasRect.width <= 10f || canvasRect.height <= 10f) return;
            BuildGraphModel(analysis);
            if (_nodes.Count == 0)
            {
                _zoom = 1f;
                _panOffset = new Vector2(canvasRect.width * 0.5f, canvasRect.height * 0.5f);
                _needsAutoFit = false;
                return;
            }

            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            foreach (var n in _nodes)
            {
                minX = Mathf.Min(minX, n.worldPos.x);
                minY = Mathf.Min(minY, n.worldPos.y);
                maxX = Mathf.Max(maxX, n.worldPos.x + n.worldSize.x);
                maxY = Mathf.Max(maxY, n.worldPos.y + n.worldSize.y);
            }

            float worldW = Mathf.Max(120f, maxX - minX);
            float worldH = Mathf.Max(120f, maxY - minY);
            float pad = 56f;
            float fitZoomX = (canvasRect.width - pad * 2f) / worldW;
            float fitZoomY = (canvasRect.height - pad * 2f) / worldH;
            _zoom = Mathf.Clamp(Mathf.Min(fitZoomX, fitZoomY, 1.05f), MinZoom, MaxZoom);

            Vector2 worldCenter = new Vector2((minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
            _panOffset = new Vector2(canvasRect.width * 0.5f, canvasRect.height * 0.5f) - worldCenter * _zoom;
            _needsAutoFit = false;
        }

        public void FocusOnState(Rect canvasRect, StateEntry activeState)
        {
            if (activeState == null) return;
            if (activeState.ownerStateMachine != null && activeState.ownerStateMachine != CurrentMachine)
            {
                RebuildBreadcrumbsTo(activeState.ownerStateMachine);
            }
            if (canvasRect.width <= 10f || canvasRect.height <= 10f) return;

            Vector2 worldCenter = activeState.position + new Vector2(NodeWidth * 0.5f, StateNodeHeight * 0.5f);
            _panOffset = new Vector2(canvasRect.width * 0.5f, canvasRect.height * 0.5f) - worldCenter * _zoom;
            _needsAutoFit = false;
        }

        public void Draw(
            Rect rect,
            LayerAnalysisResult analysis,
            AnimatorPreviewEngine engine,
            Func<AnimatorCondition, bool> evalCondition,
            TransitionEntry externalHoveredTransition)
        {
            InitStyles();

            if (analysis == null || analysis.rootStateMachine == null)
            {
                GUI.Box(rect, GUIContent.none, EditorStyles.helpBox);
                GUI.Label(rect, "レイヤーを選択してください", EditorStyles.centeredGreyMiniLabel);
                return;
            }

            if (CurrentMachine == null || (BreadcrumbPath.Count > 0 && BreadcrumbPath[0] != analysis.rootStateMachine))
            {
                SetLayer(analysis);
            }

            Rect topBarRect = new Rect(rect.x, rect.y, rect.width, 26f);
            Rect canvasRect = new Rect(rect.x, rect.y + 26f, rect.width, Mathf.Max(60f, rect.height - 26f));
            _lastCanvasRect = canvasRect;

            StateEntry activeState = null;
            StateEntry nextState = null;
            AnimatorStateInfo curStateInfo = default;
            AnimatorStateInfo nextStateInfo = default;
            AnimatorTransitionInfo trInfo = default;
            bool inTransition = false;

            if (engine != null && engine.IsPreviewing)
            {
                curStateInfo = engine.GetCurrentStateInfo(analysis.layerIndex);
                activeState = AnimatorLayerAnalyzer.FindStateByStateInfo(analysis, curStateInfo);
                inTransition = engine.IsInTransition(analysis.layerIndex);
                if (inTransition)
                {
                    nextStateInfo = engine.GetNextStateInfo(analysis.layerIndex);
                    nextState = AnimatorLayerAnalyzer.FindStateByStateInfo(analysis, nextStateInfo);
                    trInfo = engine.GetTransitionInfo(analysis.layerIndex);
                }
            }

            DrawGraphToolbar(topBarRect, canvasRect, analysis, activeState);

            BuildGraphModel(analysis);
            if (_needsAutoFit && Event.current.type == EventType.Repaint)
            {
                FitToView(canvasRect, analysis);
            }
            else if (_needsAutoFit && canvasRect.width > 20f && canvasRect.height > 20f)
            {
                FitToView(canvasRect, analysis);
            }

            UpdateScreenTransforms();

            GUI.BeginClip(canvasRect);
            Rect localRect = new Rect(0f, 0f, canvasRect.width, canvasRect.height);

            DrawBackgroundAndGrid(localRect);
            HandleCanvasEvents(localRect, analysis, evalCondition);

            VisualEdgeBundle hoveredBundle = null;
            if (!string.IsNullOrEmpty(_hoveredEdgeKey))
            {
                hoveredBundle = _bundles.FirstOrDefault(b => b.key == _hoveredEdgeKey);
            }

            DrawEdges(activeState, nextState, inTransition, trInfo, evalCondition, hoveredBundle, externalHoveredTransition);
            DrawNodes(analysis, activeState, nextState, inTransition, curStateInfo, nextStateInfo);

            if (hoveredBundle != null)
            {
                DrawHoverHud(localRect, hoveredBundle, evalCondition);
            }
            else
            {
                DrawCanvasHint(localRect);
            }

            GUI.EndClip();
        }

        private void DrawGraphToolbar(Rect barRect, Rect canvasRect, LayerAnalysisResult analysis, StateEntry activeState)
        {
            EditorGUI.DrawRect(barRect, new Color(0.19f, 0.19f, 0.21f));
            EditorGUI.DrawRect(new Rect(barRect.x, barRect.yMax - 1f, barRect.width, 1f), new Color(0.08f, 0.08f, 0.09f));

            GUILayout.BeginArea(barRect);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Space(6f);

            int clickedBreadcrumb = -1;
            for (int i = 0; i < BreadcrumbPath.Count; i++)
            {
                var sm = BreadcrumbPath[i];
                string name = i == 0 ? analysis.layerName : sm.name;
                bool isLast = i == BreadcrumbPath.Count - 1;
                if (i > 0)
                {
                    GUILayout.Label("▸", EditorStyles.miniLabel, GUILayout.Width(12f));
                }
                if (isLast)
                {
                    GUILayout.Label(name, EditorStyles.boldLabel);
                }
                else if (GUILayout.Button(name, EditorStyles.miniButton))
                {
                    clickedBreadcrumb = i;
                }
            }

            GUILayout.FlexibleSpace();

            ClickArrowToTransition = GUILayout.Toggle(ClickArrowToTransition, "矢印クリックで即遷移", EditorStyles.miniButton, GUILayout.Height(19f));

            if (GUILayout.Button("Fit", EditorStyles.miniButton, GUILayout.Width(36f), GUILayout.Height(19f)))
            {
                FitToView(canvasRect, analysis);
            }

            GUI.enabled = activeState != null;
            if (GUILayout.Button("現在ステート", EditorStyles.miniButton, GUILayout.Width(82f), GUILayout.Height(19f)))
            {
                FocusOnState(canvasRect, activeState);
            }
            GUI.enabled = true;

            GUILayout.Label(Mathf.RoundToInt(_zoom * 100f) + "%", EditorStyles.miniLabel, GUILayout.Width(38f));
            GUILayout.Space(4f);
            EditorGUILayout.EndHorizontal();
            GUILayout.EndArea();

            if (clickedBreadcrumb >= 0)
            {
                int targetIdx = clickedBreadcrumb;
                DeferOrRun(() => NavigateToBreadcrumb(targetIdx));
            }
        }

        private void BuildGraphModel(LayerAnalysisResult analysis)
        {
            _nodes.Clear();
            _bundles.Clear();
            _nodeByKey.Clear();
            if (analysis == null || CurrentMachine == null) return;

            var stateEntries = analysis.statesByMachine.TryGetValue(CurrentMachine, out var list)
                ? list
                : new List<StateEntry>();

            bool needsAutoLayout = ShouldUseFallbackLayout(stateEntries);
            Vector2[] fallbackPositions = needsAutoLayout ? ComputeGridPositions(stateEntries.Count) : null;

            for (int i = 0; i < stateEntries.Count; i++)
            {
                var se = stateEntries[i];
                Vector2 pos = needsAutoLayout ? fallbackPositions[i] : se.position;
                if (needsAutoLayout) se.position = pos;

                string motionTitle = se.effectiveMotion != null ? se.effectiveMotion.name : "(No Motion)";
                var node = new VisualNode
                {
                    key = "STATE:" + se.fullPathHash,
                    kind = VisualNodeKind.State,
                    title = se.name,
                    subtitle = motionTitle,
                    worldPos = pos,
                    worldSize = new Vector2(NodeWidth, StateNodeHeight),
                    stateEntry = se,
                    isDefaultState = se.state == CurrentMachine.defaultState
                };
                _nodes.Add(node);
                _nodeByKey[node.key] = node;
            }

            foreach (var childSm in CurrentMachine.stateMachines)
            {
                var subSm = childSm.stateMachine;
                if (subSm == null) continue;
                Vector2 smPos = new Vector2(childSm.position.x, childSm.position.y);
                var node = new VisualNode
                {
                    key = "SM:" + subSm.GetInstanceID(),
                    kind = VisualNodeKind.SubMachine,
                    title = subSm.name,
                    subtitle = "Sub-StateMachine",
                    worldPos = smPos,
                    worldSize = new Vector2(SubSmNodeWidth, SubSmNodeHeight),
                    subMachine = subSm
                };
                _nodes.Add(node);
                _nodeByKey[node.key] = node;
            }

            Vector2 entryPos = needsAutoLayout
                ? new Vector2(-240f, -60f)
                : new Vector2(CurrentMachine.entryPosition.x, CurrentMachine.entryPosition.y);
            var entryNode = new VisualNode
            {
                key = "SPECIAL:ENTRY",
                kind = VisualNodeKind.Entry,
                title = "Entry",
                worldPos = entryPos,
                worldSize = new Vector2(SpecialNodeWidth, SpecialNodeHeight)
            };
            _nodes.Add(entryNode);
            _nodeByKey[entryNode.key] = entryNode;

            Vector2 anyPos = needsAutoLayout
                ? new Vector2(-240f, 30f)
                : new Vector2(CurrentMachine.anyStatePosition.x, CurrentMachine.anyStatePosition.y);
            var anyNode = new VisualNode
            {
                key = "SPECIAL:ANY",
                kind = VisualNodeKind.AnyState,
                title = "Any State",
                worldPos = anyPos,
                worldSize = new Vector2(SpecialNodeWidth, SpecialNodeHeight)
            };
            _nodes.Add(anyNode);
            _nodeByKey[anyNode.key] = anyNode;

            Vector2 exitPos = needsAutoLayout
                ? new Vector2(Mathf.Max(260f, stateEntries.Count * 60f), 0f)
                : new Vector2(CurrentMachine.exitPosition.x, CurrentMachine.exitPosition.y);
            var exitNode = new VisualNode
            {
                key = "SPECIAL:EXIT",
                kind = VisualNodeKind.Exit,
                title = "Exit",
                worldPos = exitPos,
                worldSize = new Vector2(SpecialNodeWidth, SpecialNodeHeight)
            };
            _nodes.Add(exitNode);
            _nodeByKey[exitNode.key] = exitNode;

            VisualNode upNode = null;
            if (CurrentMachine != analysis.rootStateMachine &&
                analysis.parentMachineMap.TryGetValue(CurrentMachine, out var parentSm))
            {
                upNode = new VisualNode
                {
                    key = "SPECIAL:UP",
                    kind = VisualNodeKind.UpParent,
                    title = "(Up) " + parentSm.name,
                    subMachine = parentSm,
                    worldPos = new Vector2(CurrentMachine.parentStateMachinePosition.x, CurrentMachine.parentStateMachinePosition.y),
                    worldSize = new Vector2(SubSmNodeWidth, SpecialNodeHeight)
                };
                _nodes.Add(upNode);
                _nodeByKey[upNode.key] = upNode;
            }

            var bundleMap = new Dictionary<string, VisualEdgeBundle>();

            if (CurrentMachine.defaultState != null &&
                analysis.stateByAsset.TryGetValue(CurrentMachine.defaultState, out var defEntry) &&
                _nodeByKey.TryGetValue("STATE:" + defEntry.fullPathHash, out var defNode))
            {
                AddImplicitBundle(bundleMap, entryNode, defNode);
            }

            if (analysis.entryTransitionsByMachine.TryGetValue(CurrentMachine, out var entryTransitions))
            {
                foreach (var tr in entryTransitions)
                {
                    var dest = ResolveVisualDestination(tr, analysis, exitNode, upNode);
                    if (dest != null) AddEdgeToBundle(bundleMap, entryNode, dest, tr);
                }
            }

            if (analysis.anyTransitionsByMachine.TryGetValue(CurrentMachine, out var anyTransitions))
            {
                foreach (var tr in anyTransitions)
                {
                    var dest = ResolveVisualDestination(tr, analysis, exitNode, upNode);
                    if (dest != null) AddEdgeToBundle(bundleMap, anyNode, dest, tr);
                }
            }

            foreach (var se in stateEntries)
            {
                if (!_nodeByKey.TryGetValue("STATE:" + se.fullPathHash, out var srcNode)) continue;
                foreach (var tr in se.outgoingTransitions)
                {
                    var dest = ResolveVisualDestination(tr, analysis, exitNode, upNode);
                    if (dest != null) AddEdgeToBundle(bundleMap, srcNode, dest, tr);
                }
            }

            foreach (var childSm in CurrentMachine.stateMachines)
            {
                var subSm = childSm.stateMachine;
                if (subSm == null) continue;
                if (!_nodeByKey.TryGetValue("SM:" + subSm.GetInstanceID(), out var srcNode)) continue;
                if (analysis.smTransitionsBySourceMachine.TryGetValue(subSm, out var smTransitions))
                {
                    foreach (var tr in smTransitions)
                    {
                        var dest = ResolveVisualDestination(tr, analysis, exitNode, upNode);
                        if (dest != null) AddEdgeToBundle(bundleMap, srcNode, dest, tr);
                    }
                }
            }

            _bundles.AddRange(bundleMap.Values);
        }

        private VisualNode ResolveVisualDestination(
            TransitionEntry tr,
            LayerAnalysisResult analysis,
            VisualNode exitNode,
            VisualNode upNode)
        {
            if (tr.isExit) return exitNode;

            if (tr.transition != null && tr.transition.destinationState != null)
            {
                if (analysis.stateByAsset.TryGetValue(tr.transition.destinationState, out var destStateEntry))
                {
                    if (_nodeByKey.TryGetValue("STATE:" + destStateEntry.fullPathHash, out var directNode))
                    {
                        return directNode;
                    }
                    var childSm = FindDirectChildMachineContaining(CurrentMachine, destStateEntry.ownerStateMachine, analysis);
                    if (childSm != null && _nodeByKey.TryGetValue("SM:" + childSm.GetInstanceID(), out var smNode))
                    {
                        return smNode;
                    }
                    return upNode;
                }
            }

            if (tr.destinationStateMachine != null)
            {
                if (_nodeByKey.TryGetValue("SM:" + tr.destinationStateMachine.GetInstanceID(), out var smNode))
                {
                    return smNode;
                }
                return upNode;
            }

            return null;
        }

        private static AnimatorStateMachine FindDirectChildMachineContaining(
            AnimatorStateMachine parent,
            AnimatorStateMachine target,
            LayerAnalysisResult analysis)
        {
            if (parent == null || target == null) return null;
            var cur = target;
            int guard = 0;
            while (cur != null && guard++ < 32)
            {
                if (!analysis.parentMachineMap.TryGetValue(cur, out var p)) return null;
                if (p == parent) return cur;
                cur = p;
            }
            return null;
        }

        private static void AddImplicitBundle(Dictionary<string, VisualEdgeBundle> map, VisualNode src, VisualNode dst)
        {
            string key = src.key + "->" + dst.key;
            if (!map.TryGetValue(key, out var bundle))
            {
                bundle = new VisualEdgeBundle
                {
                    key = key,
                    source = src,
                    dest = dst,
                    isImplicitEntry = true,
                    isSelfLoop = src == dst
                };
                map[key] = bundle;
            }
        }

        private static void AddEdgeToBundle(Dictionary<string, VisualEdgeBundle> map, VisualNode src, VisualNode dst, TransitionEntry tr)
        {
            string key = src.key + "->" + dst.key;
            if (!map.TryGetValue(key, out var bundle))
            {
                bundle = new VisualEdgeBundle
                {
                    key = key,
                    source = src,
                    dest = dst,
                    isImplicitEntry = false,
                    isSelfLoop = src == dst
                };
                map[key] = bundle;
            }
            bundle.isImplicitEntry = false;
            bundle.transitions.Add(tr);
        }

        private static bool ShouldUseFallbackLayout(List<StateEntry> states)
        {
            if (states.Count <= 1) return false;
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            foreach (var s in states)
            {
                minX = Mathf.Min(minX, s.position.x);
                minY = Mathf.Min(minY, s.position.y);
                maxX = Mathf.Max(maxX, s.position.x);
                maxY = Mathf.Max(maxY, s.position.y);
            }
            return (maxX - minX) < 10f && (maxY - minY) < 10f;
        }

        private static Vector2[] ComputeGridPositions(int count)
        {
            var result = new Vector2[count];
            int cols = Mathf.Clamp(Mathf.CeilToInt(Mathf.Sqrt(count)), 1, 5);
            for (int i = 0; i < count; i++)
            {
                int row = i / cols;
                int col = i % cols;
                result[i] = new Vector2(col * 220f, (row - 1) * 84f);
            }
            return result;
        }

        private void UpdateScreenTransforms()
        {
            foreach (var n in _nodes)
            {
                Vector2 topLeft = n.worldPos * _zoom + _panOffset;
                Vector2 size = n.worldSize * _zoom;
                n.screenRect = new Rect(topLeft.x, topLeft.y, size.x, size.y);
            }

            var reverseLookup = new HashSet<string>();
            foreach (var b in _bundles)
            {
                reverseLookup.Add(b.key);
            }

            foreach (var b in _bundles)
            {
                if (b.isSelfLoop)
                {
                    Rect r = b.source.screenRect;
                    Vector2 p0 = new Vector2(r.center.x - r.width * 0.22f, r.yMin);
                    Vector2 p1 = new Vector2(r.center.x - r.width * 0.28f, r.yMin - 26f * _zoom);
                    Vector2 p2 = new Vector2(r.center.x + r.width * 0.28f, r.yMin - 26f * _zoom);
                    Vector2 p3 = new Vector2(r.center.x + r.width * 0.22f, r.yMin);
                    b.loopPoints = new[] { p0, p1, p2, p3 };
                    b.startScreen = p0;
                    b.endScreen = p3;
                    b.midScreen = (p1 + p2) * 0.5f;
                    continue;
                }

                Vector2 srcCenter = b.source.screenRect.center;
                Vector2 dstCenter = b.dest.screenRect.center;
                Vector2 dir = dstCenter - srcCenter;
                if (dir.sqrMagnitude < 0.001f) dir = Vector2.right;
                dir.Normalize();

                Vector2 perp = new Vector2(-dir.y, dir.x);
                bool hasReverse = reverseLookup.Contains(b.dest.key + "->" + b.source.key);
                float offsetAmt = hasReverse ? 7.5f * _zoom : 0f;

                Vector2 pStart = srcCenter + perp * offsetAmt;
                Vector2 pEnd = dstCenter + perp * offsetAmt;

                b.startScreen = ClipLineToRect(pStart, pEnd, b.source.screenRect);
                b.endScreen = ClipLineToRect(pEnd, pStart, b.dest.screenRect);
                b.midScreen = (b.startScreen + b.endScreen) * 0.5f;
            }
        }

        private static Vector2 ClipLineToRect(Vector2 inside, Vector2 outside, Rect rect)
        {
            Vector2 d = outside - inside;
            if (d.sqrMagnitude < 0.0001f) return inside;

            float tMin = 1f;
            if (Mathf.Abs(d.x) > 0.0001f)
            {
                float tx1 = (rect.xMin - inside.x) / d.x;
                float tx2 = (rect.xMax - inside.x) / d.x;
                if (tx1 > 0f && tx1 < tMin) tMin = tx1;
                if (tx2 > 0f && tx2 < tMin) tMin = tx2;
            }
            if (Mathf.Abs(d.y) > 0.0001f)
            {
                float ty1 = (rect.yMin - inside.y) / d.y;
                float ty2 = (rect.yMax - inside.y) / d.y;
                if (ty1 > 0f && ty1 < tMin) tMin = ty1;
                if (ty2 > 0f && ty2 < tMin) tMin = ty2;
            }
            return inside + d * Mathf.Clamp01(tMin);
        }

        private void DrawBackgroundAndGrid(Rect localRect)
        {
            EditorGUI.DrawRect(localRect, new Color(0.145f, 0.145f, 0.155f));
            if (Event.current.type != EventType.Repaint) return;

            Handles.BeginGUI();
            DrawGridLines(localRect, 20f * _zoom, new Color(1f, 1f, 1f, 0.035f));
            DrawGridLines(localRect, 100f * _zoom, new Color(1f, 1f, 1f, 0.075f));
            Handles.EndGUI();
        }

        private void DrawGridLines(Rect rect, float spacing, Color color)
        {
            if (spacing < 6f) return;
            Handles.color = color;

            float ox = _panOffset.x % spacing;
            if (ox < 0f) ox += spacing;
            for (float x = ox; x < rect.width; x += spacing)
            {
                Handles.DrawLine(new Vector3(x, 0f, 0f), new Vector3(x, rect.height, 0f));
            }

            float oy = _panOffset.y % spacing;
            if (oy < 0f) oy += spacing;
            for (float y = oy; y < rect.height; y += spacing)
            {
                Handles.DrawLine(new Vector3(0f, y, 0f), new Vector3(rect.width, y, 0f));
            }
        }

        private void DrawEdges(
            StateEntry activeState,
            StateEntry nextState,
            bool inTransition,
            AnimatorTransitionInfo trInfo,
            Func<AnimatorCondition, bool> evalCondition,
            VisualEdgeBundle hoveredBundle,
            TransitionEntry externalHoveredTransition)
        {
            if (Event.current.type != EventType.Repaint) return;

            Handles.BeginGUI();

            foreach (var b in _bundles)
            {
                bool isExternalMatch = externalHoveredTransition != null && b.transitions.Contains(externalHoveredTransition);
                bool isHovered = b == hoveredBundle || isExternalMatch;
                bool isSelected = b.key == _selectedEdgeKey;

                bool isTransitioningNow = inTransition && activeState != null && nextState != null &&
                                          b.source.stateEntry == activeState && b.dest.stateEntry == nextState;

                bool isFromActive = activeState != null &&
                                    (b.source.stateEntry == activeState || b.source.kind == VisualNodeKind.AnyState);

                bool allMuted = b.transitions.Count > 0 && b.transitions.All(t => t.isMuted);
                bool anySolo = b.transitions.Any(t => t.isSolo);
                bool anySatisfied = b.transitions.Any(t => !t.isMuted && AreAllConditionsSatisfied(t, evalCondition));

                Color color;
                float width;
                if (isTransitioningNow)
                {
                    color = new Color(1f, 0.85f, 0.25f, 1f);
                    width = 4.2f;
                }
                else if (isHovered || isSelected)
                {
                    color = new Color(0.32f, 0.82f, 1f, 1f);
                    width = 3.8f;
                }
                else if (b.isImplicitEntry)
                {
                    color = new Color(0.28f, 0.78f, 0.45f, 0.85f);
                    width = 2.2f;
                }
                else if (allMuted)
                {
                    color = new Color(0.75f, 0.30f, 0.30f, 0.40f);
                    width = 1.5f;
                }
                else if (isFromActive && anySatisfied)
                {
                    color = new Color(0.42f, 0.94f, 0.56f, 0.96f);
                    width = 3.0f;
                }
                else if (anySolo)
                {
                    color = new Color(0.35f, 0.95f, 0.45f, 0.9f);
                    width = 2.8f;
                }
                else if (isFromActive)
                {
                    color = new Color(0.94f, 0.96f, 1f, 0.92f);
                    width = 2.6f;
                }
                else
                {
                    color = new Color(0.72f, 0.75f, 0.80f, 0.55f);
                    width = 2.0f;
                }

                Handles.color = color;
                if (b.isSelfLoop && b.loopPoints != null)
                {
                    Handles.DrawAAPolyLine(width, b.loopPoints[0], b.loopPoints[1], b.loopPoints[2], b.loopPoints[3]);
                    DrawArrowChevrons(b.loopPoints[2], b.loopPoints[3], color, b.transitions.Count > 1, 0.75f);
                }
                else
                {
                    Handles.DrawAAPolyLine(width, b.startScreen, b.endScreen);
                    DrawArrowChevrons(b.startScreen, b.endScreen, color, b.transitions.Count > 1, 0.5f);
                }

                if (isTransitioningNow && !b.isSelfLoop)
                {
                    Vector2 pulsePos = Vector2.Lerp(b.startScreen, b.endScreen, Mathf.Clamp01(trInfo.normalizedTime));
                    Handles.color = new Color(0.30f, 0.92f, 1f, 1f);
                    Handles.DrawSolidDisc(pulsePos, Vector3.forward, Mathf.Max(4f, 6f * _zoom));
                }
            }

            Handles.EndGUI();

            if (_zoom >= 0.55f)
            {
                foreach (var b in _bundles)
                {
                    if (b.transitions.Count <= 1) continue;
                    Rect pill = new Rect(b.midScreen.x - 13f, b.midScreen.y - 9f, 26f, 18f);
                    EditorGUI.DrawRect(pill, new Color(0.12f, 0.14f, 0.18f, 0.92f));
                    GUI.Label(pill, "×" + b.transitions.Count, _badgeTextStyle);
                }
            }
        }

        private void DrawArrowChevrons(Vector2 from, Vector2 to, Color color, bool multi, float tPos)
        {
            Vector2 dir = to - from;
            float len = dir.magnitude;
            if (len < 12f) return;
            dir /= len;
            Vector2 perp = new Vector2(-dir.y, dir.x);
            float sz = Mathf.Clamp(8.5f * _zoom, 5.5f, 12f);

            int count = multi ? 2 : 1;
            for (int i = 0; i < count; i++)
            {
                float offset = multi ? (i == 0 ? -sz * 0.55f : sz * 0.55f) : 0f;
                Vector2 tip = Vector2.Lerp(from, to, tPos) + dir * (sz * 0.5f + offset);
                Vector2 backL = tip - dir * sz + perp * (sz * 0.55f);
                Vector2 backR = tip - dir * sz - perp * (sz * 0.55f);
                Handles.color = color;
                Handles.DrawAAConvexPolygon(tip, backL, backR);
            }
        }

        private void DrawNodes(
            LayerAnalysisResult analysis,
            StateEntry activeState,
            StateEntry nextState,
            bool inTransition,
            AnimatorStateInfo curInfo,
            AnimatorStateInfo nextInfo)
        {
            foreach (var n in _nodes)
            {
                Rect r = n.screenRect;
                Color bodyColor = GetNodeBodyColor(n);

                bool isActiveNode = n.kind == VisualNodeKind.State && n.stateEntry == activeState;
                bool isNextNode = inTransition && n.kind == VisualNodeKind.State && n.stateEntry == nextState;
                bool isActiveSubSm = n.kind == VisualNodeKind.SubMachine && activeState != null &&
                                     analysis.MachineContainsState(n.subMachine, activeState.state);
                bool isSelectedNode = (n.kind == VisualNodeKind.State && n.stateEntry == SelectedState) ||
                                      (n.kind == VisualNodeKind.SubMachine && n.subMachine == SelectedSubMachine);

                // Drop shadow
                EditorGUI.DrawRect(new Rect(r.x + 2f, r.y + 3f, r.width, r.height), new Color(0f, 0f, 0f, 0.35f));

                // Outer highlight border
                if (isActiveNode || isActiveSubSm)
                {
                    DrawBorder(r, new Color(0.28f, 0.80f, 1f, 1f), 2.5f);
                }
                else if (isNextNode)
                {
                    DrawBorder(r, new Color(1f, 0.82f, 0.25f, 1f), 2.2f);
                }
                else if (isSelectedNode)
                {
                    DrawBorder(r, new Color(0.95f, 0.97f, 1f, 0.95f), 2f);
                }
                else
                {
                    DrawBorder(r, new Color(0.08f, 0.08f, 0.09f, 0.95f), 1.5f);
                }

                // Body
                EditorGUI.DrawRect(r, bodyColor);

                // Sub-SM inner frame cue
                if (n.kind == VisualNodeKind.SubMachine)
                {
                    DrawBorder(new Rect(r.x + 3f, r.y + 3f, r.width - 6f, r.height - 6f), new Color(1f, 1f, 1f, 0.20f), 1f);
                }

                // Top sheen
                EditorGUI.DrawRect(new Rect(r.x, r.y, r.width, 2f), new Color(1f, 1f, 1f, 0.14f));

                // Title & subtitle
                _nodeTitleStyle.fontSize = Mathf.Clamp(Mathf.RoundToInt(11f * _zoom), 8, 13);
                _nodeSubStyle.fontSize = Mathf.Clamp(Mathf.RoundToInt(9f * _zoom), 7, 11);

                if (n.kind == VisualNodeKind.State || n.kind == VisualNodeKind.SubMachine)
                {
                    float titleH = r.height * 0.52f;
                    GUI.Label(new Rect(r.x + 6f, r.y + 3f, r.width - 12f, titleH), n.title, _nodeTitleStyle);
                    if (_zoom >= 0.65f)
                    {
                        string sub = isActiveSubSm && activeState != null ? "▶ " + activeState.name : n.subtitle;
                        GUI.Label(new Rect(r.x + 6f, r.y + titleH - 1f, r.width - 12f, r.height - titleH - 6f), sub, _nodeSubStyle);
                    }
                }
                else
                {
                    GUI.Label(r, n.title, _nodeTitleStyle);
                }

                // Live progress bar at bottom of active/next state node (Unity Animator signature look)
                if (isActiveNode)
                {
                    float barH = Mathf.Max(4f, 6f * _zoom);
                    Rect track = new Rect(r.x + 2f, r.yMax - barH - 2f, r.width - 4f, barH);
                    EditorGUI.DrawRect(track, new Color(0.08f, 0.10f, 0.14f, 0.9f));
                    float norm = curInfo.normalizedTime >= 0f ? (curInfo.normalizedTime % 1f) : 0f;
                    EditorGUI.DrawRect(new Rect(track.x, track.y, track.width * norm, track.height), new Color(0.28f, 0.78f, 1f, 1f));
                }
                else if (isNextNode)
                {
                    float barH = Mathf.Max(3f, 5f * _zoom);
                    Rect track = new Rect(r.x + 2f, r.yMax - barH - 2f, r.width - 4f, barH);
                    EditorGUI.DrawRect(track, new Color(0.08f, 0.10f, 0.14f, 0.9f));
                    float norm = nextInfo.normalizedTime >= 0f ? (nextInfo.normalizedTime % 1f) : 0f;
                    EditorGUI.DrawRect(new Rect(track.x, track.y, track.width * norm, track.height), new Color(1f, 0.82f, 0.25f, 1f));
                }

                // SMB badge (top-right corner) when State or Sub-StateMachine has behaviours attached
                if (_zoom >= 0.55f)
                {
                    int smbCount = 0;
                    if (n.kind == VisualNodeKind.State && n.stateEntry != null && n.stateEntry.behaviours != null)
                    {
                        smbCount = n.stateEntry.behaviours.Length;
                    }
                    else if (n.kind == VisualNodeKind.SubMachine && n.subMachine != null && n.subMachine.behaviours != null)
                    {
                        smbCount = n.subMachine.behaviours.Length;
                    }

                    if (smbCount > 0)
                    {
                        string smbTag = smbCount > 1 ? "SMB×" + smbCount : "SMB";
                        float bw = smbCount > 1 ? 42f : 30f;
                        Rect badgeRect = new Rect(r.xMax - bw - 3f, r.y + 3f, bw, 14f);
                        EditorGUI.DrawRect(badgeRect, new Color(0.46f, 0.28f, 0.72f, 0.94f));
                        GUI.Label(badgeRect, smbTag, _badgeTextStyle);
                    }
                }
            }
        }

        private static Color GetNodeBodyColor(VisualNode n)
        {
            switch (n.kind)
            {
                case VisualNodeKind.Entry: return new Color(0.21f, 0.56f, 0.32f);
                case VisualNodeKind.AnyState: return new Color(0.18f, 0.53f, 0.55f);
                case VisualNodeKind.Exit: return new Color(0.60f, 0.22f, 0.22f);
                case VisualNodeKind.UpParent: return new Color(0.32f, 0.38f, 0.48f);
                case VisualNodeKind.SubMachine: return new Color(0.24f, 0.34f, 0.47f);
                case VisualNodeKind.State:
                    return n.isDefaultState ? new Color(0.78f, 0.47f, 0.14f) : new Color(0.30f, 0.32f, 0.36f);
                default: return new Color(0.30f, 0.32f, 0.36f);
            }
        }

        private static void DrawBorder(Rect r, Color c, float thickness)
        {
            EditorGUI.DrawRect(new Rect(r.x - thickness, r.y - thickness, r.width + thickness * 2f, thickness), c);
            EditorGUI.DrawRect(new Rect(r.x - thickness, r.yMax, r.width + thickness * 2f, thickness), c);
            EditorGUI.DrawRect(new Rect(r.x - thickness, r.y, thickness, r.height), c);
            EditorGUI.DrawRect(new Rect(r.xMax, r.y, thickness, r.height), c);
        }

        private void DrawHoverHud(Rect localRect, VisualEdgeBundle bundle, Func<AnimatorCondition, bool> evalCondition)
        {
            if (Event.current.type != EventType.Repaint) return;

            var lines = new List<string>();
            if (bundle.isImplicitEntry)
            {
                lines.Add("Default Entry → " + bundle.dest.title);
            }
            else
            {
                int maxShow = Mathf.Min(bundle.transitions.Count, 4);
                for (int i = 0; i < maxShow; i++)
                {
                    var tr = bundle.transitions[i];
                    string condSummary;
                    if (tr.conditions == null || tr.conditions.Length == 0)
                    {
                        condSummary = tr.hasExitTime ? "ExitTime(" + tr.exitTime.ToString("0.##") + ")" : "条件なし";
                    }
                    else
                    {
                        condSummary = string.Join(" & ", tr.conditions.Select(c =>
                            (evalCondition != null && evalCondition(c) ? "✓" : "○") + " " +
                            AnimatorLayerAnalyzer.FormatCondition(c, null)));
                    }
                    if (tr.isMuted) condSummary = "[MUTE] " + condSummary;
                    lines.Add("• " + condSummary);
                }
                if (bundle.transitions.Count > maxShow)
                {
                    lines.Add("... 他 " + (bundle.transitions.Count - maxShow) + " 件");
                }
            }

            float hudW = Mathf.Min(localRect.width - 20f, 380f);
            float hudH = 38f + lines.Count * 16f;
            Rect hudRect = new Rect(10f, localRect.height - hudH - 10f, hudW, hudH);

            EditorGUI.DrawRect(hudRect, new Color(0.08f, 0.09f, 0.11f, 0.90f));
            DrawBorder(hudRect, new Color(0.32f, 0.80f, 1f, 0.7f), 1f);

            string title = bundle.source.title + " → " + bundle.dest.title +
                           (bundle.isImplicitEntry ? "" : (bundle.transitions.Count > 1 ? "  (クリックで選択して遷移)" : "  (クリックで遷移)"));
            GUI.Label(new Rect(hudRect.x + 8f, hudRect.y + 5f, hudRect.width - 16f, 18f), title, _hudTitleStyle);

            float y = hudRect.y + 24f;
            foreach (var line in lines)
            {
                GUI.Label(new Rect(hudRect.x + 8f, y, hudRect.width - 16f, 16f), line, _hudLineStyle);
                y += 16f;
            }
        }

        private void DrawCanvasHint(Rect localRect)
        {
            if (Event.current.type != EventType.Repaint) return;
            Rect hintRect = new Rect(10f, localRect.height - 24f, localRect.width - 20f, 18f);
            GUI.Label(hintRect, "ドラッグ: 移動 / ホイール: ズーム / F: 全体表示 / 矢印クリック: 遷移 / ステートWクリック: Jump", _nodeSubStyle);
        }

        private void HandleCanvasEvents(
            Rect localRect,
            LayerAnalysisResult analysis,
            Func<AnimatorCondition, bool> evalCondition)
        {
            Event e = Event.current;
            if (!localRect.Contains(e.mousePosition) && !_isPanning)
            {
                if (_hoveredEdgeKey != null)
                {
                    _hoveredEdgeKey = null;
                    HoveredTransitionFromGraph = null;
                }
                return;
            }

            if (e.type == EventType.MouseMove)
            {
                VisualNode hitNode = HitTestNode(e.mousePosition);
                VisualEdgeBundle hitEdge = hitNode == null ? HitTestEdge(e.mousePosition) : null;
                string nextHover = hitEdge != null ? hitEdge.key : null;
                if (nextHover != _hoveredEdgeKey)
                {
                    _hoveredEdgeKey = nextHover;
                    HoveredTransitionFromGraph = hitEdge != null && hitEdge.transitions.Count > 0 ? hitEdge.transitions[0] : null;
                    OnRequestRepaint?.Invoke();
                }
                return;
            }

            if (e.type == EventType.ScrollWheel)
            {
                float oldZoom = _zoom;
                float factor = e.delta.y > 0 ? 0.90f : 1.10f;
                _zoom = Mathf.Clamp(_zoom * factor, MinZoom, MaxZoom);
                Vector2 worldAtMouse = (e.mousePosition - _panOffset) / oldZoom;
                _panOffset = e.mousePosition - worldAtMouse * _zoom;
                _needsAutoFit = false;
                e.Use();
                return;
            }

            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.F)
            {
                FitToView(_lastCanvasRect, analysis);
                e.Use();
                return;
            }

            if (e.type == EventType.MouseDown)
            {
                if (e.button == 2 || (e.button == 0 && e.alt))
                {
                    _isPanning = true;
                    _panMoved = false;
                    _panStartMouse = e.mousePosition;
                    e.Use();
                    return;
                }

                if (e.button == 0)
                {
                    VisualNode hitNode = HitTestNode(e.mousePosition);
                    if (hitNode != null)
                    {
                        HandleNodeClick(hitNode, e.clickCount);
                        e.Use();
                        return;
                    }

                    VisualEdgeBundle hitEdge = HitTestEdge(e.mousePosition);
                    if (hitEdge != null)
                    {
                        HandleEdgeClick(hitEdge, e.clickCount, evalCondition);
                        e.Use();
                        return;
                    }

                    _isPanning = true;
                    _panMoved = false;
                    _panStartMouse = e.mousePosition;
                    e.Use();
                }
            }
            else if (e.type == EventType.MouseDrag && _isPanning)
            {
                if ((e.mousePosition - _panStartMouse).sqrMagnitude > 4f)
                {
                    _panMoved = true;
                }
                _panOffset += e.delta;
                _needsAutoFit = false;
                e.Use();
            }
            else if (e.type == EventType.MouseUp && _isPanning)
            {
                if (!_panMoved && e.button == 0)
                {
                    DeferOrRun(() =>
                    {
                        SelectedState = null;
                        SelectedSubMachine = null;
                        SelectedEdgeTransitions.Clear();
                        _selectedEdgeKey = null;
                        OnSelectionChanged?.Invoke();
                    });
                }
                _isPanning = false;
                e.Use();
            }
        }

        private void HandleNodeClick(VisualNode node, int clickCount)
        {
            switch (node.kind)
            {
                case VisualNodeKind.State:
                    var stateEntry = node.stateEntry;
                    DeferOrRun(() =>
                    {
                        _selectedEdgeKey = null;
                        SelectedEdgeTransitions.Clear();
                        SelectedState = stateEntry;
                        SelectedSubMachine = null;
                        OnSelectionChanged?.Invoke();
                        if (stateEntry != null && stateEntry.state != null)
                        {
                            OnSelectStateAsset?.Invoke(stateEntry.state);
                        }
                        if (clickCount >= 2 && stateEntry != null)
                        {
                            OnJumpToState?.Invoke(stateEntry);
                        }
                    });
                    break;

                case VisualNodeKind.SubMachine:
                    var subSm = node.subMachine;
                    DeferOrRun(() =>
                    {
                        _selectedEdgeKey = null;
                        SelectedEdgeTransitions.Clear();
                        SelectedState = null;
                        SelectedSubMachine = subSm;
                        OnSelectionChanged?.Invoke();
                        if (clickCount >= 2 && subSm != null)
                        {
                            EnterSubStateMachine(subSm);
                        }
                    });
                    break;

                case VisualNodeKind.UpParent:
                    if (BreadcrumbPath.Count >= 2)
                    {
                        int parentIdx = BreadcrumbPath.Count - 2;
                        DeferOrRun(() => NavigateToBreadcrumb(parentIdx));
                    }
                    break;
            }
        }

        private void HandleEdgeClick(VisualEdgeBundle bundle, int clickCount, Func<AnimatorCondition, bool> evalCondition)
        {
            var capturedTransitions = new List<TransitionEntry>(bundle.transitions);
            string edgeKey = bundle.key;
            DeferOrRun(() =>
            {
                SelectedState = null;
                SelectedSubMachine = null;
                _selectedEdgeKey = edgeKey;
                SelectedEdgeTransitions.Clear();
                SelectedEdgeTransitions.AddRange(capturedTransitions);
                OnSelectionChanged?.Invoke();
            });

            if (bundle.isImplicitEntry || bundle.transitions.Count == 0) return;
            if (!ClickArrowToTransition && clickCount < 2) return;

            if (bundle.transitions.Count == 1)
            {
                var tr = bundle.transitions[0];
                DeferOrRun(() => OnTriggerTransition?.Invoke(tr));
                return;
            }

            var menu = new GenericMenu();
            for (int i = 0; i < bundle.transitions.Count; i++)
            {
                var tr = bundle.transitions[i];
                string condText = tr.conditions == null || tr.conditions.Length == 0
                    ? (tr.hasExitTime ? "ExitTime(" + tr.exitTime.ToString("0.##") + ")" : "条件なし")
                    : string.Join(" & ", tr.conditions.Select(c => AnimatorLayerAnalyzer.FormatCondition(c, null)));
                string label = "#" + (i + 1) + " → " + tr.destinationLabel + " [" + condText + "]";
                if (tr.isMuted)
                {
                    menu.AddDisabledItem(new GUIContent(label + " (Mute)"));
                }
                else
                {
                    var captured = tr;
                    bool satisfied = AreAllConditionsSatisfied(tr, evalCondition);
                    menu.AddItem(new GUIContent(label), satisfied, () => OnTriggerTransition?.Invoke(captured));
                }
            }
            menu.ShowAsContext();
        }

        private VisualNode HitTestNode(Vector2 mousePos)
        {
            for (int i = _nodes.Count - 1; i >= 0; i--)
            {
                if (_nodes[i].screenRect.Contains(mousePos))
                {
                    return _nodes[i];
                }
            }
            return null;
        }

        private VisualEdgeBundle HitTestEdge(Vector2 mousePos)
        {
            const float threshold = 9f;
            VisualEdgeBundle best = null;
            float bestDist = threshold;

            foreach (var b in _bundles)
            {
                float d;
                if (b.isSelfLoop && b.loopPoints != null)
                {
                    d = Mathf.Min(
                        DistanceToSegment(mousePos, b.loopPoints[0], b.loopPoints[1]),
                        Mathf.Min(
                            DistanceToSegment(mousePos, b.loopPoints[1], b.loopPoints[2]),
                            DistanceToSegment(mousePos, b.loopPoints[2], b.loopPoints[3])));
                }
                else
                {
                    d = DistanceToSegment(mousePos, b.startScreen, b.endScreen);
                }

                if (d < bestDist)
                {
                    bestDist = d;
                    best = b;
                }
            }

            return best;
        }

        private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float sq = ab.sqrMagnitude;
            if (sq < 0.0001f) return Vector2.Distance(p, a);
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / sq);
            Vector2 proj = a + ab * t;
            return Vector2.Distance(p, proj);
        }

        private static bool AreAllConditionsSatisfied(TransitionEntry tr, Func<AnimatorCondition, bool> evalCondition)
        {
            if (tr == null || evalCondition == null || tr.conditions == null || tr.conditions.Length == 0)
                return false;
            foreach (var c in tr.conditions)
            {
                if (!evalCondition(c)) return false;
            }
            return true;
        }

        private void InitStyles()
        {
            if (_nodeTitleStyle != null) return;

            _nodeTitleStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.96f, 0.97f, 0.99f) },
                clipping = TextClipping.Clip
            };

            _nodeSubStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(0.84f, 0.87f, 0.91f, 0.85f) },
                clipping = TextClipping.Clip
            };

            _badgeTextStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.55f, 0.88f, 1f) }
            };

            _hudTitleStyle = new GUIStyle(EditorStyles.boldLabel)
            {
                normal = { textColor = new Color(0.45f, 0.86f, 1f) },
                clipping = TextClipping.Clip
            };

            _hudLineStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                normal = { textColor = new Color(0.92f, 0.94f, 0.97f) },
                clipping = TextClipping.Clip
            };
        }
    }
}
