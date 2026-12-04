using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Unity.Entities;

namespace Transit_Scope.code
{
    // Shared lanes couple widths, junction tangents and arrow distances. Independent
    // components can retain their finished bands while a neighbouring route changes.
    internal sealed class RouteGeometryCache
    {
        private sealed class Group
        {
            public readonly HashSet<RouteTrack> Tracks = new();
            public readonly Dictionary<Entity, Bezier4x3?> Curves = new();
            public readonly RouteStatisticsSnapshot Geometry = new();
        }

        private Dictionary<Entity, RouteTrack> m_Previous = new();
        private Dictionary<RouteTrack, Group> m_Groups = new();
        private float[] m_Widths;
        private object m_Revision = new();

        public void Clear()
        {
            m_Previous.Clear();
            m_Groups.Clear();
            m_Widths = null;
            m_Revision = new object();
        }

        private static Bezier4x3? ReadCurve(EntityManager entities, Entity lane)
        {
            if (!entities.Exists(lane) || !entities.HasComponent<Curve>(lane) || entities.HasComponent<Deleted>(lane) ||
                entities.HasComponent<Game.Tools.Temp>(lane)) return null;
            return entities.GetComponentData<Curve>(lane).m_Bezier;
        }

        public IEnumerable<int> Build(EntityManager entities, RouteOverlayBuilder builder,
            Dictionary<Entity, RouteTrack> inputs, RouteStatisticsSnapshot snapshot)
        {
            var widths = new float[RouteVisualizationKinds.Ordered.Length];
            bool widthsChanged = m_Widths == null;
            foreach (var kind in RouteVisualizationKinds.Ordered)
            {
                widths[(int)kind] = builder.SingleWidth(kind);
                widthsChanged |= m_Widths != null && widths[(int)kind] != m_Widths[(int)kind];
            }
            var current = new Dictionary<Entity, RouteTrack>();
            var occupants = new Dictionary<Entity, List<RouteTrack>>();
            foreach (var pair in inputs)
            {
                var track = pair.Value;
                if (m_Previous.TryGetValue(pair.Key, out var old) && old.CanReuse(track)) track = old;
                current.Add(pair.Key, track);
                foreach (var step in track.Steps)
                {
                    if (!occupants.TryGetValue(step.Lane, out var users)) occupants.Add(step.Lane, users = new List<RouteTrack>());
                    if (users.Count == 0 || users[users.Count - 1] != track) users.Add(track);
                }
                yield return 2;
            }
            if (widthsChanged) builder.ResetLaneCache();
            else builder.PruneLaneCache(occupants);
            var nextGroups = new Dictionary<RouteTrack, Group>();
            var visited = new HashSet<RouteTrack>();
            var pending = new Queue<RouteTrack>();
            bool changed = current.Count != m_Previous.Count || widthsChanged;
            foreach (var seed in current.Values)
            {
                if (!visited.Add(seed)) continue;
                var group = new Group();
                pending.Enqueue(seed);
                while (pending.Count > 0)
                {
                    var track = pending.Dequeue();
                    group.Tracks.Add(track);
                    foreach (var step in track.Steps)
                    {
                        if (group.Curves.ContainsKey(step.Lane)) continue;
                        group.Curves.Add(step.Lane, ReadCurve(entities, step.Lane));
                        foreach (var neighbour in occupants[step.Lane])
                            if (visited.Add(neighbour)) pending.Enqueue(neighbour);
                    }
                    yield return 2;
                }
                bool reusable = m_Groups.TryGetValue(seed, out var previous) && !widthsChanged &&
                    previous.Tracks.SetEquals(group.Tracks);
                if (reusable)
                    foreach (var lane in group.Curves)
                        if (!previous.Curves.TryGetValue(lane.Key, out var old) ||
                            !System.Nullable.Equals(old, lane.Value)) { reusable = false; break; }
                if (reusable)
                {
                    group = previous;
                    snapshot.ReusedGroups++;
                    snapshot.ReusedLanes += group.Curves.Count;
                }
                else
                {
                    snapshot.RebuiltGroups++;
                    changed = true;
                    builder.Clear();
                    foreach (var track in group.Tracks)
                    {
                        for (int i = 0; i < track.Steps.Count; i++)
                            builder.Add(track.Steps[i].Lane, track.Steps[i].Range, track, i);
                        yield return 2;
                    }
                    foreach (var stage in builder.FinishInSlices(entities, group.Geometry)) yield return stage;
                    snapshot.ReusedLanes += group.Geometry.ReusedLanes;
                    snapshot.RebuiltLanes += group.Geometry.RebuiltLanes;
                    foreach (var track in group.Tracks)
                    {
                        if (!track.HasWalkingHead) continue;
                        var head = new RouteBand(default, track.Kind, widths[(int)track.Kind], new RouteJoint(), new RouteJoint());
                        head.WalkingHead = track;
                        head.Start.Distance = head.End.Distance = 0f;
                        group.Geometry.OverlayBands.Add(head);
                        group.Geometry.Walkers.Add(track);
                    }
                }
                foreach (var track in group.Tracks) nextGroups.Add(track, group);
                snapshot.OverlayBands.AddRange(group.Geometry.OverlayBands);
                snapshot.Walkers.AddRange(group.Geometry.Walkers);
                snapshot.MissingCurveTargets += group.Geometry.MissingCurveTargets;
                yield return 2;
            }
            m_Previous = current;
            m_Groups = nextGroups;
            m_Widths = widths;
            if (changed) m_Revision = new object();
            snapshot.GeometryRevision = m_Revision;
        }
    }
}
