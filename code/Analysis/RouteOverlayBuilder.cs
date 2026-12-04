using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Transit_Scope.code
{
    internal sealed class RouteJoint
    {
        public float3 Position;
        public float3 Tangent;
        public float Width;
        public float Distance = float.NaN;
        public readonly List<RouteBand> Bands = new();

        public void Add(RouteBand band, float3 position, float3 tangent)
        {
            Bands.Add(band);
            Position += (position - Position) / Bands.Count;
            Width = math.max(Width, band.Width);
            Tangent += math.normalizesafe(tangent);
        }
    }

    internal sealed class RouteBand
    {
        public Bezier4x3 Curve;
        public readonly RouteVisualizationKind Kind;
        public readonly float Width;
        public RouteJoint Start, End;
        public float Length;
        public float2 Range;
        public bool Connector;
        public RouteTrack WalkingHead;
        public readonly List<(RouteTrack Track, int Index)> Visits = new();

        public float GetConsumed()
        {
            float consumed = 1f;
            foreach (var visit in Visits)
            {
                float t;
                if (!Connector) t = visit.Track.Consumed(visit.Index, Range);
                else if (visit.Track.Cursor < visit.Index) t = 0f;
                else if (visit.Track.Cursor > visit.Index + 1) t = 1f;
                else if (visit.Track.Cursor == visit.Index && visit.Track.Consumed(visit.Index, visit.Track.Steps[visit.Index].Range) < 0.999f) t = 0f;
                else MathUtils.Distance(Curve, visit.Track.Position, out t);
                consumed = math.min(consumed, t);
                if (consumed == 0f) break;
            }
            return consumed;
        }

        public RouteBand(Bezier4x3 curve, RouteVisualizationKind kind, float width, RouteJoint start, RouteJoint end)
        {
            Curve = curve;
            Width = width;
            Kind = kind;
            Start = start;
            End = end;
            start.Add(this, curve.a, curve.b - curve.a);
            end.Add(this, curve.d, curve.d - curve.c);
        }

        public void JoinEnds()
        {
            float3 first = Curve.b - Curve.a;
            float3 last = Curve.d - Curve.c;
            Curve.a = Start.Position;
            Curve.d = End.Position;
            Curve.b = Curve.a + math.length(first) * math.normalizesafe(Start.Tangent, math.normalizesafe(first));
            Curve.c = Curve.d - math.length(last) * math.normalizesafe(End.Tangent, math.normalizesafe(last));
            Length = MathUtils.Length(Curve);
        }
    }
    internal sealed class RouteOverlayBuilder
    {
        private readonly struct Endpoint
        {
            public readonly float T;
            public readonly RouteTrack Source;
            public readonly int Index;
            public readonly int Slot;
            public readonly int Change;

            public Endpoint(float t, RouteTrack source, int index, int slot, int change)
            {
                T = t;
                Source = source;
                Index = index;
                Slot = slot;
                Change = change;
            }
        }

        // Both directions use the same lane coordinate system for side-by-side placement.
        private static readonly int KindCount = RouteVisualizationKinds.Ordered.Length;
        private readonly Dictionary<Entity, List<Endpoint>> m_Lanes = new();
        private readonly Dictionary<(RouteTrack, int), int> m_Visits = new();
        private readonly HashSet<(RouteTrack Track, int Index, int Slot)> m_Active = new();
        private readonly float[] m_SingleWidths = new float[KindCount];
        public float SingleWidth(RouteVisualizationKind kind) => m_SingleWidths[(int)kind];

        public static Entity GetPrefab(RouteConfigurationData config, RouteVisualizationKind kind) => kind switch
        {
            RouteVisualizationKind.Watercraft => config.m_WatercraftPathVisualization,
            RouteVisualizationKind.Aircraft => config.m_AircraftPathVisualization,
            RouteVisualizationKind.Train => config.m_TrainPathVisualization,
            RouteVisualizationKind.Human => config.m_HumanPathVisualization,
            RouteVisualizationKind.Bicycle => config.m_BicyclePathVisualization,
            _ => config.m_CarPathVisualization
        };

        public void SetWidths(RouteConfigurationData config, PrefabSystem prefabs)
        {
            foreach (var kind in RouteVisualizationKinds.Ordered)
                m_SingleWidths[(int)kind] = prefabs.TryGetPrefab<RoutePrefab>(GetPrefab(config, kind), out var route)
                    ? 2f * route.m_Width : 0f;
        }
        private readonly int[] m_Counts = new int[2 * KindCount];
        private readonly float[] m_Widths = new float[2 * KindCount];

        private readonly Dictionary<(Entity, float, int), RouteJoint> m_Joints = new();
        private readonly Dictionary<(RouteTrack, int), RouteBand> m_First = new(), m_Last = new();
        private Entity m_Target;
        // Store unjoined sections, so rejoining a changed route never mutates the displayed snapshot.
        private sealed class LaneGeometry
        {
            public Bezier4x3 Original;
            public readonly List<(Entity Source, int FromEnd, float T, int Slot, int Change)> Events = new();
            public readonly List<(Bezier4x3 Curve, float2 Range, float Width, int Slot,
                (Entity Source, int FromEnd)[] Visits)> Sections = new();
        }

        private readonly Dictionary<Entity, LaneGeometry> m_LaneCache = new();
        private readonly Dictionary<Entity, RouteTrack> m_CurrentTracks = new();
        public void ResetLaneCache() => m_LaneCache.Clear();
        public void PruneLaneCache(Dictionary<Entity, List<RouteTrack>> active)
        {
            var removed = new List<Entity>();
            foreach (var lane in m_LaneCache.Keys)
                if (!active.ContainsKey(lane)) removed.Add(lane);
            foreach (var lane in removed) m_LaneCache.Remove(lane);
        }

        private static (Entity, int, float, int, int) Describe(Endpoint e) =>
            (e.Source.Source, e.Source.Steps.Count - e.Index, e.T, e.Slot, e.Change);

        private bool BuildLane(Bezier4x3 curve, List<Endpoint> events, List<RouteBand> bands)
        {
            bool hit = m_LaneCache.TryGetValue(m_Target, out var cached) &&
                cached.Original.Equals(curve) && cached.Events.Count == events.Count;
            for (int i = 0; hit && i < events.Count; i++)
                hit = cached.Events[i].Equals(Describe(events[i]));
            if (hit)
            {
                m_CurrentTracks.Clear();
                foreach (var e in events) m_CurrentTracks[e.Source.Source] = e.Source;
                foreach (var section in cached.Sections)
                {
                    var range = section.Range;
                    var band = new RouteBand(section.Curve, RouteVisualizationKinds.Ordered[section.Slot % KindCount],
                        section.Width, GetJoint(range.x, section.Slot), GetJoint(range.y, section.Slot)) { Range = range };
                    foreach (var visit in section.Visits)
                    {
                        var track = m_CurrentTracks[visit.Source];
                        BindVisit(band, track, track.Steps.Count - visit.FromEnd);
                    }
                    bands.Add(band);
                }
                return true;
            }
            cached = new LaneGeometry { Original = curve };
            foreach (var e in events) cached.Events.Add(Describe(e));
            int first = bands.Count;
            Sweep(curve, events, bands);
            for (int i = first; i < bands.Count; i++)
            {
                var band = bands[i];
                int slot = (int)band.Kind + (band.Range.x > band.Range.y ? KindCount : 0);
                var visits = new (Entity, int)[band.Visits.Count];
                for (int j = 0; j < visits.Length; j++)
                {
                    var visit = band.Visits[j];
                    visits[j] = (visit.Track.Source, visit.Track.Steps.Count - visit.Index);
                }
                cached.Sections.Add((band.Curve, band.Range, band.Width, slot, visits));
            }
            m_LaneCache[m_Target] = cached;
            return false;
        }

        private void BindVisit(RouteBand band, RouteTrack track, int index)
        {
            var key = (track, index);
            band.Visits.Add(key);
            var range = track.Steps[index].Range;
            if (band.Range.x == range.x) m_First[key] = band;
            if (band.Range.y == range.y) m_Last[key] = band;
        }

        public void Clear()
        {
            m_CurrentTracks.Clear();
            m_Lanes.Clear();
            m_Joints.Clear();
            m_First.Clear();
            m_Last.Clear();
        }

        private RouteJoint GetJoint(float t, int slot)
        {
            var key = (m_Target, t, slot);
            if (!m_Joints.TryGetValue(key, out var joint))
                m_Joints.Add(key, joint = new RouteJoint());
            return joint;
        }

        private void JoinBands(List<RouteBand> bands)
        {
            foreach (var _ in JoinInSlices(bands)) { }
        }

        private IEnumerable<int> JoinInSlices(List<RouteBand> bands)
        {
            int work = 0;
            // Only join intervals that actually follow each other on a source's itinerary.
            foreach (var pair in m_Last)
            {
                if ((++work & 63) == 0) yield return 2;
                var (track, index) = pair.Key;
                if (!m_First.TryGetValue((track, index + 1), out var next)) continue;
                var end = pair.Value.End;
                var start = next.Start;
                if (end == start) continue;
                float snap = m_SingleWidths[(int)track.Kind] * 0.3125f;
                if (math.distance(end.Position, start.Position) > snap) continue;
                int count = end.Bands.Count + start.Bands.Count;
                end.Position += (start.Position - end.Position) * ((float)start.Bands.Count / count);
                end.Width = math.max(end.Width, start.Width);
                end.Tangent += start.Tangent;
                foreach (var attached in start.Bands)
                {
                    if (attached.Start == start) attached.Start = end;
                    if (attached.End == start) attached.End = end;
                    end.Bands.Add(attached);
                }
                start.Bands.Clear();
            }
            var connectors = new Dictionary<(RouteJoint, RouteJoint), RouteBand>();
            foreach (var pair in m_Last)
            {
                if ((++work & 63) == 0) yield return 2;
                var (track, index) = pair.Key;
                if (!m_First.TryGetValue((track, index + 1), out var next)) continue;
                var end = pair.Value.End;
                var start = next.Start;
                if (end == start) continue;
                if (!connectors.TryGetValue((end, start), out var link))
                {
                    float3 chord = math.normalizesafe(start.Position - end.Position);
                    var curve = NetUtils.FitCurve(end.Position, math.normalizesafe(end.Tangent, chord),
                        math.normalizesafe(start.Tangent, chord), start.Position);
                    link = new RouteBand(curve, track.Kind, math.min(end.Width, start.Width), end, start) { Connector = true };
                    connectors.Add((end, start), link);
                    bands.Add(link);
                }
                link.Visits.Add((track, index));
            }
            foreach (var band in bands)
            {
                band.JoinEnds();
                if ((++work & 63) == 0) yield return 2;
            }
            var pending = new Queue<RouteJoint>();
            foreach (var root in m_Joints.Values)
            {
                if (!float.IsNaN(root.Distance)) continue;
                root.Distance = 0f;
                pending.Enqueue(root);
                while (pending.Count > 0)
                {
                    if ((++work & 63) == 0) yield return 2;
                    var joint = pending.Dequeue();
                    foreach (var band in joint.Bands)
                    {
                        bool forward = band.Start == joint;
                        var other = forward ? band.End : band.Start;
                        if (!float.IsNaN(other.Distance)) continue;
                        other.Distance = joint.Distance + (forward ? band.Length : -band.Length);
                        pending.Enqueue(other);
                    }
                }
            }
        }

        public void Add(Entity target, float2 interval, RouteTrack source, int index)
        {
            if (target == Entity.Null || !math.all(math.isfinite(interval))) return;
            interval = math.saturate(interval);
            if (interval.x == interval.y) return;

            if (!m_Lanes.TryGetValue(target, out var events))
            {
                events = new List<Endpoint>();
                m_Lanes.Add(target, events);
            }
            int slot = (int)source.Kind + (interval.x > interval.y ? KindCount : 0);
            events.Add(new Endpoint(math.cmin(interval), source, index, slot, 1));
            events.Add(new Endpoint(math.cmax(interval), source, index, slot, -1));
        }

        public void Finish(EntityManager entities, RouteStatisticsSnapshot snapshot)
        {
            foreach (var _ in FinishInSlices(entities, snapshot)) { }
        }

        public IEnumerable<int> FinishInSlices(EntityManager entities, RouteStatisticsSnapshot snapshot)
        {
            foreach (var lane in m_Lanes)
            {
                Entity target = lane.Key;
                if (!entities.Exists(target) || entities.HasComponent<Deleted>(target) ||
                    entities.HasComponent<Game.Tools.Temp>(target)) continue;
                if (!entities.HasComponent<Curve>(target))
                {
                    snapshot.MissingCurveTargets++;
                    continue;
                }
                var curve = entities.GetComponentData<Curve>(target).m_Bezier;
                m_Target = target;
                if (BuildLane(curve, lane.Value, snapshot.OverlayBands)) snapshot.ReusedLanes++;
                else snapshot.RebuiltLanes++;
                yield return 2;
            }
            foreach (int stage in JoinInSlices(snapshot.OverlayBands)) yield return stage;
            Clear();
        }

        private void Sweep(Bezier4x3 curve, List<Endpoint> events, List<RouteBand> bands)
        {
            events.Sort((a, b) => a.T.CompareTo(b.T));
            m_Visits.Clear();
            m_Active.Clear();
            System.Array.Clear(m_Counts, 0, m_Counts.Length);
            int i = 0;
            while (i < events.Count)
            {
                float start = events[i].T;
                do
                {
                    Endpoint e = events[i++];
                    if (e.Change > 0) m_Active.Add((e.Source, e.Index, e.Slot));
                    else m_Active.Remove((e.Source, e.Index, e.Slot));
                    var key = (e.Source, e.Slot);
                    m_Visits.TryGetValue(key, out int before);
                    int after = before + e.Change;
                    if (before == 0) m_Counts[e.Slot]++;
                    if (after == 0)
                    {
                        m_Counts[e.Slot]--;
                        m_Visits.Remove(key);
                    }
                    else m_Visits[key] = after;
                } while (i < events.Count && events[i].T == start);

                if (i < events.Count && m_Visits.Count > 0)
                    AddBands(curve, new float2(start, events[i].T), bands);
            }
        }

        private void AddBands(Bezier4x3 curve, float2 range, List<RouteBand> bands)
        {
            float totalWidth = 0f;
            for (int slot = 0; slot < m_Counts.Length; slot++)
            {
                int count = m_Counts[slot];
                float width = count == 0 ? 0f : m_SingleWidths[slot % KindCount] * (4f - 21f / (6f + count));
                m_Widths[slot] = width;
                totalWidth += width;
            }
            float left = -0.5f * totalWidth;
            for (int slot = 0; slot < m_Widths.Length; slot++)
            {
                float width = m_Widths[slot];
                if (width == 0f) continue;
                float offset = left + 0.5f * width;
                var shifted = OffsetCurve(curve, offset);
                float2 directed = slot < KindCount ? range : range.yx;
                var section = MathUtils.Cut(shifted, range);
                if (slot >= KindCount) section = MathUtils.Invert(section);
                var band = new RouteBand(section, RouteVisualizationKinds.Ordered[slot % KindCount], width,
                    GetJoint(directed.x, slot), GetJoint(directed.y, slot));
                band.Range = directed;
                foreach (var visit in m_Active)
                {
                    if (visit.Slot != slot) continue;
                    BindVisit(band, visit.Track, visit.Index);
                }
                bands.Add(band);
                left += width;
            }
        }

        private static Bezier4x3 OffsetCurve(Bezier4x3 curve, float offset)
        {
            if (offset != 0f) curve = NetUtils.OffsetCurveLeftSmooth(curve, new float2(offset));
            float3 lift = new float3(0f, 0.15f, 0f);
            return new Bezier4x3(curve.a + lift, curve.b + lift, curve.c + lift, curve.d + lift);
        }
    }
}
