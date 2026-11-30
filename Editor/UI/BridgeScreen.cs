using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityTools.Editor
{
    /// <summary>
    /// 플레이 화면을 밖에서 누르고 끌고, 지금 보이는 UI 를 글로 적는다 — 에이전트 브릿지 명령 <c>tap</c>·<c>drag</c>·<c>ui</c>.
    ///
    /// 입력 모듈을 거치지 않고 UI 이벤트(누름·뗌·클릭·끌기)를 직접 보낸다. 그래서 입력 방식(옛 Input Manager·Input
    /// System)과 상관없이 버튼·스크롤이 받는다. 대신 게임 코드가 <c>Input.GetMouseButton</c> 처럼 입력을 직접 읽는
    /// 곳은 못 받는다.
    ///
    /// 좌표는 <c>shot</c> 그림과 같은 기준이다 — 왼쪽 위가 (0,0), 게임 화면 픽셀.
    /// </summary>
    [InitializeOnLoad]
    public static class BridgeScreen
    {
        private const double TapHold = 0.1;
        private const double DragSeconds = 0.3;
        private const int ListLimit = 200;

        // 마우스 왼쪽 버튼의 포인터 번호(입력 모듈이 쓰는 값). 손가락이면 0 부터다.
        private const int PointerId = -1;

        private static readonly List<(double at, Action act)> Steps = new();

        static BridgeScreen()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            AgentBridge.Register("tap", Tap);
            AgentBridge.Register("drag", Drag);
            AgentBridge.Register("ui", List);

            EditorApplication.update += Step;
            EditorApplication.playModeStateChanged += _ => Steps.Clear();
        }

        // ── 명령 ───────────────────────────────────────────────────────────────

        /// <summary>tap &lt;x&gt; &lt;y&gt; | tap &lt;이름·경로&gt; | tap "&lt;글자&gt;"</summary>
        private static bool Tap(string argument, StringBuilder report)
        {
            if (!Ready(report, true, out var events)) return false;

            if (argument.Trim().Length == 0)
            {
                report.AppendLine("!! 형식: tap <x> <y>  또는  tap <이름>  또는  tap \"<글자>\"");
                return false;
            }

            if (!TryPoint(argument, report, out Vector2 point, out string what, 2)) return false;

            var data = Press(events, point, report, what);
            if (data == null) return false;

            Later(TapHold, () => Release(events, data));
            AgentBridge.Hold(TapHold + 0.2);
            return true;
        }

        /// <summary>drag &lt;x1&gt; &lt;y1&gt; &lt;x2&gt; &lt;y2&gt; [초] | drag &lt;이름·경로·"글자"&gt; &lt;dx&gt; &lt;dy&gt; [초]</summary>
        private static bool Drag(string argument, StringBuilder report)
        {
            if (!Ready(report, true, out var events)) return false;

            var parts = Split(argument);
            Vector2 from, to;
            string what;
            int used;

            if (parts.Count >= 4 && parts.Take(4).All(p => TryNumber(p, out _)))
            {
                from = ToScreen(Number(parts[0]), Number(parts[1]));
                to = ToScreen(Number(parts[2]), Number(parts[3]));
                what = $"({parts[0]},{parts[1]})";
                used = 4;
            }
            else if (parts.Count >= 3 && TryNumber(parts[1], out float dx) && TryNumber(parts[2], out float dy))
            {
                if (!TryPoint(parts[0], report, out from, out what, 0)) return false;
                to = from + new Vector2(dx, -dy); // 받는 값은 아래가 + 다
                used = 3;
            }
            else
            {
                report.AppendLine("!! 형식: drag <x1> <y1> <x2> <y2> [초]  또는  drag <이름> <dx> <dy> [초]");
                return false;
            }

            double seconds = DragSeconds;
            if (parts.Count > used)
            {
                if (!TryNumber(parts[used], out float s))
                {
                    report.AppendLine($"!! 초 자리를 읽지 못했습니다: {parts[used]} (숫자만, 예: 0.5)");
                    return false;
                }

                seconds = Math.Clamp(s, 0.05, 10);
            }

            var data = Press(events, from, report, what);
            if (data == null) return false;

            int moves = Math.Max(5, (int)(seconds * 60));
            for (int i = 1; i <= moves; i++)
            {
                var at = Vector2.Lerp(from, to, i / (float)moves);
                Later(seconds * i / moves, () => Move(events, data, at));
            }

            Later(seconds + 0.02, () => Release(events, data));

            report.AppendLine($"   끌기를 받는 곳: {(data.pointerDrag != null ? PathOf(data.pointerDrag.transform) : "없음 — 누름·뗌만 갑니다")}" +
                              $" · {Top(to)} 까지 {seconds:0.##}초");
            AgentBridge.Hold(seconds + 0.3);
            return true;
        }

        /// <summary>ui [찾을 말] — 지금 화면의 버튼·끌 곳·글자를 위치와 함께 적는다.</summary>
        private static bool List(string argument, StringBuilder report)
        {
            if (!Ready(report, false, out var events)) return false;

            string filter = Fold(argument.Trim().Trim('"'));
            var lines = new List<string>();
            int hidden = 0, filtered = 0;

            foreach (var canvas in RootCanvases())
            foreach (var rect in canvas.GetComponentsInChildren<RectTransform>(false))
            {
                var go = rect.gameObject;
                string text = OwnText(go);
                var handler = Handler(go);
                bool clickable = handler == go;
                bool draggable = !clickable && ExecuteEvents.GetEventHandler<IDragHandler>(go) == go;

                // 버튼 안의 글자는 버튼 줄에 붙어 나온다.
                if (!clickable && handler != null && text != null) continue;
                if (!clickable && !draggable && text == null) continue;

                if (Alpha(go) <= 0.01f || !OnScreen(rect, out Rect area))
                {
                    hidden++;
                    continue;
                }

                string path = PathOf(rect);
                string label = text ?? (clickable ? ChildTexts(go) : null);
                if (filter.Length > 0 && path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (label == null || Fold(label).IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    filtered++;
                    continue;
                }

                string tag = clickable ? (Locked(go) ? "[잠김]" : "[버튼]") : draggable ? "[끌기]" : "[글]";
                string cover = Covered(events, go, area);

                lines.Add($"  {tag} {path}  {Area(area)}" +
                          (label != null ? $"  \"{Short(label)}\"" : "") + (cover != null ? $"  [가려짐 ← {cover}]" : ""));
            }

            Vector2 size = GameViewSize();
            report.AppendLine($"   화면 {size.x:0}x{size.y:0} · 왼쪽 위가 (0,0) · 버튼·끌기·글자 {lines.Count}개" +
                              (hidden > 0 ? $" · 안 보이는 것 {hidden}개 뺌" : ""));

            // 좌표를 게임 화면 크기로 바꾸는데 UI 판정은 Screen 크기로 한다 — 다르면 위치가 어긋난다.
            if (Mathf.Abs(size.x - Screen.width) > 1 || Mathf.Abs(size.y - Screen.height) > 1)
                report.AppendLine($"!! 게임 화면({size.x:0}x{size.y:0})과 Screen({Screen.width}x{Screen.height}) 크기가 달라 좌표가 어긋날 수 있습니다.");

            foreach (string line in lines.Take(ListLimit)) report.AppendLine(line);
            if (lines.Count > ListLimit)
                report.AppendLine($"  … {lines.Count - ListLimit}개 더 있습니다. ui <찾을 말> 로 좁히세요.");
            if (lines.Count == 0 && filter.Length > 0)
                report.AppendLine($"!! 보이는 것 중에 '{filter}' 가 들어간 버튼·글자가 없습니다" +
                                  (hidden > 0 ? $"(안 보이는 것 {hidden}개는 안 봤습니다)." : "."));

            return false;
        }

        // ── 누르고 떼고 끌기 ────────────────────────────────────────────────────
        // 순서와 값은 uGUI 입력 모듈(StandaloneInputModule.ProcessMousePress·ReleaseMouse·ProcessDrag)을 따른다 — 버튼·
        // 스크롤은 이 순서를 기대한다(끌기가 시작되면 누른 곳에 뗌을 먼저 보내고 클릭을 취소하는 것 등).

        private static PointerEventData Press(EventSystem events, Vector2 point, StringBuilder report, string what)
        {
            var data = new PointerEventData(events) { pointerId = PointerId, button = PointerEventData.InputButton.Left, position = point };
            var hit = HitAt(events, point);

            if (!hit.HasValue)
            {
                report.AppendLine($"!! {what} 자리에 누를 수 있는 것이 없습니다(UI 가 아닌 것은 못 누릅니다).");
                return null;
            }

            var target = hit.Value.gameObject;
            data.pointerCurrentRaycast = hit.Value;
            data.pointerPressRaycast = hit.Value;
            data.pressPosition = point;
            data.eligibleForClick = true;
            data.useDragThreshold = true;
            data.clickCount = 1;

            Enter(data, target);

            var selected = ExecuteEvents.GetEventHandler<ISelectHandler>(target);
            if (selected != events.currentSelectedGameObject) events.SetSelectedGameObject(null, data);

            var down = ExecuteEvents.ExecuteHierarchy(target, data, ExecuteEvents.pointerDownHandler);
            var click = ExecuteEvents.GetEventHandler<IPointerClickHandler>(target);
            data.pointerPress = down != null ? down : click;
            data.rawPointerPress = target;
            data.pointerClick = click;
            data.clickTime = Time.unscaledTime;

            data.pointerDrag = ExecuteEvents.GetEventHandler<IDragHandler>(target);
            if (data.pointerDrag != null) ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.initializePotentialDrag);

            if (data.pointerPress == null && data.pointerDrag == null)
            {
                report.AppendLine($"!! {what} 를 눌렀지만 받는 곳이 없습니다 — 맨 위가 {PathOf(target.transform)} 라 아무 일도 없습니다.");
                return data;
            }

            var receiver = data.pointerPress != null ? data.pointerPress : data.pointerDrag;
            report.AppendLine($"   눌렀습니다: {PathOf(receiver.transform)} · {Top(point)}" + (Locked(receiver) ? " · 잠긴 버튼" : ""));
            return data;
        }

        private static void Move(EventSystem events, PointerEventData data, Vector2 at)
        {
            if (events == null) return;

            data.delta = at - data.position;
            data.position = at;
            data.pointerCurrentRaycast = HitAt(events, at) ?? default;

            if (data.pointerDrag == null) return;

            if (!data.dragging && (!data.useDragThreshold ||
                                   (at - data.pressPosition).sqrMagnitude >= events.pixelDragThreshold * events.pixelDragThreshold))
            {
                ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.beginDragHandler);
                data.dragging = true;

                if (data.pointerPress != data.pointerDrag)
                {
                    ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerUpHandler);
                    data.eligibleForClick = false;
                    data.pointerPress = null;
                    data.rawPointerPress = null;
                }
            }

            if (data.dragging) ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.dragHandler);
        }

        private static void Release(EventSystem events, PointerEventData data)
        {
            if (events == null) return;

            var over = data.pointerCurrentRaycast.gameObject;

            ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerUpHandler);

            var clickHere = over != null ? ExecuteEvents.GetEventHandler<IPointerClickHandler>(over) : null;
            if (data.pointerClick != null && data.pointerClick == clickHere && data.eligibleForClick)
                ExecuteEvents.Execute(data.pointerClick, data, ExecuteEvents.pointerClickHandler);

            if (data.pointerDrag != null && data.dragging && over != null)
                ExecuteEvents.ExecuteHierarchy(over, data, ExecuteEvents.dropHandler);

            data.eligibleForClick = false;
            data.pointerPress = null;
            data.rawPointerPress = null;
            data.pointerClick = null;

            if (data.pointerDrag != null && data.dragging) ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.endDragHandler);

            data.dragging = false;
            data.pointerDrag = null;

            // 손가락을 뗀 것처럼 떠난다 — 들어갔던 곳 전부에서.
            Exit(data);
        }

        // 들어감·떠남은 맨 위에서 뿌리까지 부모 사슬 전부에 보낸다(모듈의 HandlePointerExitAndEnter 와 같다).
        private static void Enter(PointerEventData data, GameObject target)
        {
            data.pointerEnter = target;
            for (var t = target.transform; t != null; t = t.parent)
            {
                ExecuteEvents.Execute(t.gameObject, data, ExecuteEvents.pointerEnterHandler);
                data.hovered.Add(t.gameObject);
            }
        }

        private static void Exit(PointerEventData data)
        {
            foreach (var go in data.hovered.ToList())
                if (go != null) ExecuteEvents.Execute(go, data, ExecuteEvents.pointerExitHandler);

            data.hovered.Clear();
            data.pointerEnter = null;
        }

        // ── 무엇을 누를지 ───────────────────────────────────────────────────────

        private static bool Ready(StringBuilder report, bool presses, out EventSystem events)
        {
            events = null;

            if (!EditorApplication.isPlaying)
            {
                report.AppendLine("!! 플레이 모드가 아닙니다. play 먼저 넣으세요.");
                return false;
            }

            // 보는 것(ui)은 누구 플레이든 된다. 누르는 것은 사람이나 다른 세션이 하던 플레이를 건드리므로 막는다.
            if (presses && !AgentBridge.PlayIsMine(out string why))
            {
                AgentBridge.RefuseBatch(report, why);
                return false;
            }

            events = EventSystem.current;
            if (events != null) return true;

            report.AppendLine("!! 지금 씬에 EventSystem 이 없어 화면을 누를 수 없습니다.");
            return false;
        }

        /// <summary>좌표, 이름·경로, "글자" 중 하나를 화면 점으로 바꾼다. 대상이 가려져 있으면 누르지 않는다.</summary>
        private static bool TryPoint(string argument, StringBuilder report, out Vector2 point, out string what, int numbers)
        {
            point = default;
            what = argument.Trim();
            var parts = Split(argument);

            if (numbers == 2 && parts.Count == 2 && TryNumber(parts[0], out float x) && TryNumber(parts[1], out float y))
            {
                point = ToScreen(x, y);
                what = $"({parts[0]},{parts[1]})";
                return true;
            }

            GameObject target = what.Length > 1 && what.StartsWith("\"") && what.EndsWith("\"")
                ? FindByText(what.Substring(1, what.Length - 2), report)
                : FindByName(what, report);

            if (target == null) return false;

            if (!OnScreen((RectTransform)target.transform, out Rect area))
            {
                report.AppendLine($"!! {PathOf(target.transform)} 가 화면 밖에 있습니다.");
                return false;
            }

            point = ToScreen(area.center.x, area.center.y);

            string cover = Covered(EventSystem.current, target, area);
            if (cover != null)
            {
                report.AppendLine($"!! {PathOf(target.transform)} 가 가려져 있어 누르지 않았습니다 — 그 자리 맨 위는 {cover}");
                return false;
            }

            return true;
        }

        private static GameObject FindByName(string name, StringBuilder report)
        {
            var all = RootCanvases().SelectMany(c => c.GetComponentsInChildren<RectTransform>(true)).ToList();
            var matches = all.Where(r => Matches(r, name)).ToList();
            var active = matches.Where(r => r.gameObject.activeInHierarchy).ToList();

            if (active.Count == 1) return active[0].gameObject;

            if (active.Count > 1)
            {
                Ambiguous(report, $"'{name}' 가 {active.Count}개", active.Select(r => r.gameObject));
                return null;
            }

            if (matches.Count > 0)
            {
                report.AppendLine($"!! {PathOf(matches[0])} 가 꺼져 있습니다.");
                return null;
            }

            string leaf = name.Contains('/') ? name.Substring(name.LastIndexOf('/') + 1) : name;
            var near = all.Where(r => r.gameObject.activeInHierarchy && r.name.IndexOf(leaf, StringComparison.OrdinalIgnoreCase) >= 0)
                .Take(5).Select(PathOf).ToList();
            report.AppendLine($"!! '{name}' 를 화면에서 찾지 못했습니다." + (near.Count > 0 ? " 비슷한 것: " + string.Join(" · ", near) : ""));
            return null;
        }

        private static bool Matches(RectTransform rect, string name)
        {
            if (!name.Contains('/')) return rect.name == name;

            string path = PathOf(rect);
            return path == name || path.EndsWith("/" + name, StringComparison.Ordinal);
        }

        // 글자가 같은 것을 찾아, 그 글자를 누르면 반응하는 곳(버튼 등)을 대상으로 삼는다. ui 가 보여 준 그대로 넣어도
        // 맞게 띄어쓰기·줄바꿈은 접어서 비교하고, ui 가 「…」로 자른 글은 앞부분으로 맞춘다.
        private static GameObject FindByText(string text, StringBuilder report)
        {
            string wanted = Fold(text);
            bool cut = wanted.EndsWith("…");
            if (cut) wanted = wanted.Substring(0, wanted.Length - 1);

            var found = new List<GameObject>();

            foreach (var canvas in RootCanvases())
            foreach (var rect in canvas.GetComponentsInChildren<RectTransform>(false))
            {
                string own = OwnText(rect.gameObject);
                if (own == null) continue;

                string folded = Fold(own);
                if (cut ? !folded.StartsWith(wanted, StringComparison.Ordinal) : folded != wanted) continue;

                var handler = Handler(rect.gameObject);
                var target = handler != null ? handler : rect.gameObject;
                if (!found.Contains(target)) found.Add(target);
            }

            if (found.Count == 1) return found[0];

            if (found.Count == 0)
                report.AppendLine($"!! 글자 \"{text}\" 를 화면에서 찾지 못했습니다. ui 로 지금 글자를 보세요.");
            else
                Ambiguous(report, $"글자 \"{text}\" 가 {found.Count}곳", found);

            return null;
        }

        // 목록 칸처럼 경로까지 같은 것이 흔하다 — 자리를 같이 보여 좌표로 고르게 한다.
        private static void Ambiguous(StringBuilder report, string what, IEnumerable<GameObject> candidates)
        {
            report.AppendLine($"!! {what}라 누르지 않았습니다. 경로나 좌표(tap <x> <y>)로 고르세요:");
            foreach (var go in candidates.Take(8))
                report.AppendLine($"     {PathOf(go.transform)}  " +
                                  (OnScreen((RectTransform)go.transform, out Rect area) ? Area(area) : "(화면 밖)"));
        }

        // ── 화면에서 보기 ───────────────────────────────────────────────────────

        private static RaycastResult? HitAt(EventSystem events, Vector2 point)
        {
            if (events == null) return null;

            var results = new List<RaycastResult>();
            events.RaycastAll(new PointerEventData(events) { position = point }, results);
            return results.Count > 0 ? results[0] : null;
        }

        /// <summary>가운데를 눌렀을 때 맨 위에 오는 것이 이 대상(또는 같은 버튼)이 아니면 그 경로. 맞으면 null.</summary>
        private static string Covered(EventSystem events, GameObject target, Rect area)
        {
            var hit = HitAt(events, ToScreen(area.center.x, area.center.y));
            var mine = Handler(target);

            if (!hit.HasValue) return mine == target ? "(누름을 받지 않음 — Raycast Target 이 꺼져 있을 수 있음)" : null;

            var top = hit.Value.gameObject;
            if (top == target || top.transform.IsChildOf(target.transform)) return null;
            if (mine != null && Handler(top) == mine) return null;

            // 누름을 안 받는 글자는 뒤의 자기 판(부모)이 맨 위로 잡힌다 — 그건 가려진 게 아니다.
            if (mine != target && target.transform.IsChildOf(top.transform)) return null;

            return PathOf(top.transform);
        }

        private static IEnumerable<Canvas> RootCanvases() =>
            UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsSortMode.None)
                .Where(c => c.isRootCanvas && c.isActiveAndEnabled)
                .OrderByDescending(c => c.sortingOrder);

        /// <summary>왼쪽 위 기준 화면 영역. 화면과 전혀 안 겹치면 false.</summary>
        private static bool OnScreen(RectTransform rect, out Rect area)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);

            // 카메라를 안 넣은 Screen Space - Camera 캔버스는 uGUI 가 Overlay 처럼 다룬다.
            var canvas = rect.GetComponentInParent<Canvas>()?.rootCanvas;
            Camera camera = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null
                : canvas.renderMode == RenderMode.ScreenSpaceCamera ? canvas.worldCamera
                : canvas.worldCamera != null ? canvas.worldCamera : Camera.main;

            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var corner in corners)
            {
                Vector2 p = RectTransformUtility.WorldToScreenPoint(camera, corner);
                minX = Mathf.Min(minX, p.x);
                maxX = Mathf.Max(maxX, p.x);
                minY = Mathf.Min(minY, p.y);
                maxY = Mathf.Max(maxY, p.y);
            }

            Vector2 size = GameViewSize();
            area = Rect.MinMaxRect(minX, size.y - maxY, maxX, size.y - minY);
            return maxX > 0 && maxY > 0 && minX < size.x && minY < size.y && area.width > 0.5f && area.height > 0.5f;
        }

        private static float Alpha(GameObject go)
        {
            float alpha = 1f;
            foreach (var group in go.GetComponentsInParent<CanvasGroup>())
            {
                alpha *= group.alpha;
                if (group.ignoreParentGroups) break;
            }

            var graphic = go.GetComponent<Graphic>();
            if (graphic != null && graphic.enabled) alpha *= graphic.color.a;
            return alpha;
        }

        /// <summary>누르면 반응하는 곳 — 자기거나 부모. 없으면 null.</summary>
        private static GameObject Handler(GameObject go) =>
            ExecuteEvents.GetEventHandler<IPointerClickHandler>(go) ?? ExecuteEvents.GetEventHandler<IPointerDownHandler>(go);

        // 못 누르게 해 둔 버튼 — interactable 을 끈 것과 버튼 부품 자체를 끈 것(ButtonUI.IsEnable 등) 둘 다.
        private static bool Locked(GameObject go)
        {
            var selectable = go.GetComponent<Selectable>();
            return selectable != null && (!selectable.isActiveAndEnabled || !selectable.IsInteractable());
        }

        private static string OwnText(GameObject go)
        {
            string text = go.GetComponent<TMP_Text>() is { enabled: true } tmp ? tmp.text
                : go.GetComponent<Text>() is { enabled: true } legacy ? legacy.text : null;
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        // 버튼 안의 글자 전부(이름·가격 등).
        private static string ChildTexts(GameObject go)
        {
            var texts = go.GetComponentsInChildren<RectTransform>(false)
                .Where(r => r.gameObject != go)
                .Select(r => OwnText(r.gameObject))
                .Where(t => t != null)
                .Select(Fold)
                .ToList();
            return texts.Count == 0 ? null : string.Join(" / ", texts);
        }

        /// <summary>표시 태그를 빼고 띄어쓰기·줄바꿈을 한 칸으로 접는다. 목록 표시와 글자 찾기가 같은 꼴로 본다.</summary>
        private static string Fold(string text) =>
            Regex.Replace(Regex.Replace(text ?? "", "<[^<>]+>", ""), @"\s+", " ").Trim();

        private static string Short(string text)
        {
            text = Fold(text);
            return text.Length > 40 ? text.Substring(0, 40) + "…" : text;
        }

        private static string Area(Rect area) => $"({area.x:0},{area.y:0} {area.width:0}x{area.height:0})";

        private static string PathOf(Transform transform)
        {
            var names = new List<string>();
            for (var t = transform; t != null; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names);
        }

        // ── 좌표 ─────────────────────────────────────────────────────────────

        // 게임 화면 크기. shot 그림의 크기와 같다.
        private static Vector2 GameViewSize() => Handles.GetMainGameViewSize();

        /// <summary>왼쪽 위 기준 픽셀 → UI 이벤트가 쓰는 왼쪽 아래 기준.</summary>
        private static Vector2 ToScreen(float x, float y) => new(x, GameViewSize().y - y);

        private static string Top(Vector2 screen) => $"({screen.x:0},{GameViewSize().y - screen.y:0})";

        private static List<string> Split(string argument)
        {
            var parts = new List<string>();
            var current = new StringBuilder();
            bool quoted = false;

            foreach (char c in argument.Trim())
            {
                if (c == '"') quoted = !quoted;
                if (c == ' ' && !quoted)
                {
                    if (current.Length > 0) parts.Add(current.ToString());
                    current.Clear();
                    continue;
                }

                current.Append(c);
            }

            if (current.Length > 0) parts.Add(current.ToString());
            return parts;
        }

        // NaN·무한은 받지 않는다 — 단계 시각이 NaN 이면 그 단계가 영영 안 풀려 뒤가 다 막힌다.
        private static bool TryNumber(string text, out float value) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

        private static float Number(string text) => float.Parse(text, CultureInfo.InvariantCulture);

        // ── 여러 프레임에 걸친 일 ────────────────────────────────────────────────

        private static void Later(double seconds, Action act) =>
            Steps.Add((EditorApplication.timeSinceStartup + seconds, act));

        private static void Step()
        {
            if (Steps.Count == 0) return;

            if (!EditorApplication.isPlaying)
            {
                Steps.Clear();
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            while (Steps.Count > 0 && Steps[0].at <= now)
            {
                var act = Steps[0].act;
                Steps.RemoveAt(0);

                // 게임 코드가 클릭에 던져도 남은 단계(뗌·끌기 끝)는 보낸다 — 안 보내면 버튼이 눌린 채 남는다.
                try { act(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }
    }
}
