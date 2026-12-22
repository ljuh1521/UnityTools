using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;

namespace UnityTools.Editor
{
    /// <summary>
    /// 렉 조사용. 유니티 성능 측정기(Profiler)로 녹화한 프레임을 전부 훑어, 게임 루프(PlayerLoop) 안에서 자기 시간을 가장 많이 쓴
    /// 항목 순위와 GC.Alloc 을 부른 곳을 찍는다. 에디터 쪽 일(EditorLoop)은 빼고 센다.
    ///
    /// 플레이 중에 브릿지로 <c>call UnityTools.Editor.ProfileTop.Begin</c> → 기다림 →
    /// <c>call UnityTools.Editor.ProfileTop.Report 30</c>. 깊은 측정이 아니면 스크립트는 Update 단위로만 보인다.
    /// </summary>
    public static class ProfileTop
    {
        private const string Tag = "[성능·측정기]";

        /// <summary>녹화한 프레임을 훑은 결과. self·allocBy 는 녹화 전체 합이라 프레임당 값은 <see cref="PerFrame"/>으로 구한다.</summary>
        public sealed class Result
        {
            public int frames;
            public double loopMs;
            public float worstMs;
            public readonly Dictionary<string, (double ms, long calls)> self = new();

            /// <summary>GC.Alloc 을 부른 바로 위 항목별 횟수.</summary>
            public readonly Dictionary<string, long> allocBy = new();

            public double PerFrame(double total) => total / Mathf.Max(1, frames);
        }

        /// <summary>깊은 측정(모든 함수 호출 기록)을 켜고 끈다. 인자 "on"/"off". 플레이를 다시 시작해야 걸리고 매우 느리다.</summary>
        public static void Deep(string onOff)
        {
            if (onOff != "on" && onOff != "off")
            {
                Debug.LogError($"{Tag} 인자는 on 이나 off 입니다(받은 값 \"{onOff}\").");
                return;
            }

            ProfilerDriver.deepProfiling = onOff == "on";
            Debug.Log($"{Tag} 깊은 측정 {(ProfilerDriver.deepProfiling ? "켬" : "끔")}");
        }

        public static void Begin()
        {
            ProfilerDriver.ClearAllFrames();
            ProfilerDriver.enabled = true;
            Debug.Log($"{Tag} 녹화 시작");
        }

        /// <summary>녹화를 멈추고 녹화된 프레임을 전부 훑는다. 녹화가 없으면 null, 게임 루프가 든 프레임이 없으면 frames 가 0.</summary>
        public static Result Collect()
        {
            ProfilerDriver.enabled = false;

            int first = ProfilerDriver.firstFrameIndex;
            int last = ProfilerDriver.lastFrameIndex;
            if (first < 0 || last < first) return null;

            var result = new Result();

            for (int i = first; i <= last; i++)
            {
                using var view = ProfilerDriver.GetHierarchyFrameDataView(i, 0,
                    HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName, HierarchyFrameDataView.columnSelfTime, false);
                if (view == null || !view.valid) continue;

                int loop = Find(view, view.GetRootItemID(), "PlayerLoop");
                if (loop < 0) continue;

                float total = view.GetItemColumnDataAsFloat(loop, HierarchyFrameDataView.columnTotalTime);
                result.loopMs += total;
                if (total > result.worstMs) result.worstMs = total;
                result.frames++;

                Walk(view, loop, null, result);
            }

            return result;
        }

        /// <summary>녹화를 멈추고 순위를 찍는다. 인자는 보일 항목 수(기본 30).</summary>
        public static void Report(string top)
        {
            if (!int.TryParse(top, out int count) || count <= 0) count = 30;

            var result = Collect();
            if (result == null)
            {
                Debug.LogWarning($"{Tag} 녹화된 프레임이 없습니다. 먼저 Begin 을 부르세요.");
                return;
            }

            if (result.frames == 0)
            {
                Debug.LogWarning($"{Tag} 녹화는 됐지만 게임 루프가 든 프레임이 없습니다. 플레이 중에 녹화하세요.");
                return;
            }

            var log = new StringBuilder($"{Tag} {result.frames}프레임 · 게임 루프 평균 {result.PerFrame(result.loopMs):0.00}ms " +
                                        $"최대 {result.worstMs:0.0}ms — 자기 시간 순(프레임당 ms · 호출/프레임):");
            foreach (var pair in result.self.OrderByDescending(p => p.Value.ms).Take(count))
                log.Append($"\n  {result.PerFrame(pair.Value.ms):0.000}ms · {result.PerFrame(pair.Value.calls):0.0}회 · {pair.Key}");

            log.Append("\n  — GC.Alloc 을 부른 곳(프레임당 횟수):");
            foreach (var pair in result.allocBy.OrderByDescending(p => p.Value).Take(15))
                log.Append($"\n  {result.PerFrame(pair.Value):0.0}회 · {pair.Key}");

            Debug.Log(log.ToString());
        }

        private static int Find(HierarchyFrameDataView view, int id, string name)
        {
            if (view.GetItemName(id) == name) return id;

            foreach (int child in Children(view, id))
            {
                int found = Find(view, child, name);
                if (found >= 0) return found;
            }

            return -1;
        }

        private static void Walk(HierarchyFrameDataView view, int id, string parent, Result result)
        {
            string name = view.GetItemName(id);
            float ms = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnSelfTime);
            int calls = (int)view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnCalls);

            result.self.TryGetValue(name, out var v);
            result.self[name] = (v.ms + ms, v.calls + calls);

            if (name == "GC.Alloc" && parent != null)
            {
                result.allocBy.TryGetValue(parent, out long n);
                result.allocBy[parent] = n + calls;
            }

            foreach (int child in Children(view, id)) Walk(view, child, name, result);
        }

        private static List<int> Children(HierarchyFrameDataView view, int id)
        {
            var list = new List<int>();
            view.GetItemChildren(id, list);
            return list;
        }
    }
}
