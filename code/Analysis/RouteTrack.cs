using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Rendering;
using Game.Simulation;
using Game.Vehicles;
using Unity.Entities;
using Unity.Mathematics;

namespace Transit_Scope.code
{
    // Ordinals distinguish repeated visits to the same lane within one journey.
    internal sealed class RouteTrack
    {
        public readonly Entity Mover;
        public Entity Source;
        public readonly RouteVisualizationKind Kind;
        public readonly List<(Entity Lane, float2 Range)> Steps = new();
        public int Cursor;
        public float LaneT;
        private bool m_HasPosition;
        public float3 Position;
        public float3 WalkingTarget;
        public bool DrawWalkingHead;
        public bool HasWalkingHead;
        public void ClearWalkingBands() => m_WalkingBands?.Clear();

        public bool CanReuse(RouteTrack next)
        {
            if (Mover != next.Mover || Kind != next.Kind || HasWalkingHead != next.HasWalkingHead ||
                Steps.Count != next.Steps.Count || (Steps.Count > 0 && Cursor >= Steps.Count)) return false;
            for (int i = 0; i < Steps.Count; i++)
            {
                var previous = Steps[i];
                var current = next.Steps[i];
                if (previous.Lane != current.Lane || previous.Range.y != current.Range.y) return false;
                if (previous.Range.x == current.Range.x) continue;
                if (i != 0 || !OnIndexedLane || Cursor != 0 ||
                    current.Range.x < math.cmin(previous.Range) || current.Range.x > math.cmax(previous.Range)) return false;
            }
            return true;
        }
        public bool OnIndexedLane;
        private Dictionary<int, List<RouteBand>> m_WalkingBands;

        public void RegisterWalkingBand(int step, RouteBand band)
        {
            m_WalkingBands ??= new Dictionary<int, List<RouteBand>>();
            if (!m_WalkingBands.TryGetValue(step, out var bands))
                m_WalkingBands.Add(step, bands = new List<RouteBand>());
            bands.Add(band);
        }

        public bool TryWalkingSegment(out float3 start, out float3 end, out float endDistance)
        {
            start = Position + new float3(0f, 0.15f, 0f);
            end = WalkingTarget + new float3(0f, 0.15f, 0f);
            endDistance = 0f;
            if (!DrawWalkingHead) return false;
            if (OnIndexedLane && m_WalkingBands != null && m_WalkingBands.TryGetValue(Cursor, out var bands))
            {
                foreach (var band in bands)
                {
                    if (LaneT < math.cmin(band.Range) || LaneT > math.cmax(band.Range)) continue;
                    float t = (LaneT - band.Range.x) / (band.Range.y - band.Range.x);
                    end = MathUtils.Position(band.Curve, t);
                    endDistance = band.Start.Distance + t * band.Length;
                    break;
                }
            }
            return math.distancesq(start, end) > 0.01f;
        }

        public RouteTrack(Entity mover, RouteVisualizationKind kind)
        {
            Mover = mover;
            Source = mover;
            Kind = kind;
        }

        public void Update(EntityManager entities, RenderingSystem rendering)
        {
            DrawWalkingHead = false;
            OnIndexedLane = false;
            bool walking = Kind == RouteVisualizationKind.Human;
            if (!walking && Cursor >= Steps.Count) return;
            if (!entities.Exists(Mover) || entities.HasComponent<Deleted>(Mover) || entities.HasComponent<Unspawned>(Mover) ||
                (entities.HasComponent<CurrentVehicle>(Mover) &&
                 entities.Exists(entities.GetComponentData<CurrentVehicle>(Mover).m_Vehicle)))
            {
                Cursor = Steps.Count;
                return;
            }
            if (!entities.HasComponent<Transform>(Mover)) return;
            Position = RenderPosition(entities, rendering);
            Entity lane = Entity.Null;
            if (entities.HasComponent<CarCurrentLane>(Mover)) lane = entities.GetComponentData<CarCurrentLane>(Mover).m_Lane;
            else if (entities.HasComponent<HumanCurrentLane>(Mover)) lane = entities.GetComponentData<HumanCurrentLane>(Mover).m_Lane;
            else if (entities.HasComponent<TrainCurrentLane>(Mover)) lane = entities.GetComponentData<TrainCurrentLane>(Mover).m_Front.m_Lane;
            else if (entities.HasComponent<WatercraftCurrentLane>(Mover)) lane = entities.GetComponentData<WatercraftCurrentLane>(Mover).m_Lane;
            else if (entities.HasComponent<AircraftCurrentLane>(Mover)) lane = entities.GetComponentData<AircraftCurrentLane>(Mover).m_Lane;
            if (walking && entities.HasComponent<HumanNavigation>(Mover) && entities.HasComponent<HumanCurrentLane>(Mover))
            {
                var navigation = entities.GetComponentData<HumanNavigation>(Mover);
                WalkingTarget = navigation.m_TargetPosition;
                DrawWalkingHead = navigation.m_MaxSpeed > 0f && math.all(math.isfinite(WalkingTarget));
            }
            if (lane == Entity.Null)
            {
                if (!walking && m_HasPosition) Cursor = Steps.Count;
                return;
            }
            int current = Cursor;
            while (current < Steps.Count && Steps[current].Lane != lane) current++;
            if (current == Steps.Count)
            {
                if (!walking && m_HasPosition) Cursor = Steps.Count;
                return;
            }
            while (current + 1 < Steps.Count && Steps[current + 1].Lane == lane) current++;
            float3 position = Position;
            // Simulation may already have crossed the junction ahead of the visible model.
            float nearest = float.MaxValue;
            int first = Cursor;
            for (int i = first; i <= current; i++)
            {
                var step = Steps[i];
                if (!entities.HasComponent<Curve>(step.Lane)) continue;
                var curve = entities.GetComponentData<Curve>(step.Lane).m_Bezier;
                MathUtils.Distance(curve, position, out float t);
                t = math.clamp(t, math.cmin(step.Range), math.cmax(step.Range));
                float distance = math.distancesq(position, MathUtils.Position(curve, t));
                if (distance > nearest) continue;
                nearest = distance;
                Cursor = i;
                LaneT = t;
                m_HasPosition = true;
                OnIndexedLane = true;
            }
        }

        public float3 RenderPosition(EntityManager entities, RenderingSystem rendering)
        {
            if (entities.HasComponent<UpdateFrame>(Mover) && entities.HasBuffer<TransformFrame>(Mover))
            {
                var frames = entities.GetBuffer<TransformFrame>(Mover, true);
                var group = entities.GetSharedComponent<UpdateFrame>(Mover);
                ObjectInterpolateSystem.CalculateUpdateFrames(rendering.frameIndex, rendering.frameTime, group.m_Index,
                    out var a, out var b, out float fraction);
                if (a < frames.Length && b < frames.Length)
                    return ObjectInterpolateSystem.CalculateTransform(frames[(int)a], frames[(int)b], fraction).ToTransform().m_Position;
            }
            return entities.GetComponentData<Transform>(Mover).m_Position;
        }

        public float Consumed(int index, float2 range)
        {
            if (index != Cursor) return index < Cursor ? 1f : 0f;
            return m_HasPosition ? math.saturate((LaneT - range.x) / (range.y - range.x)) : 0f;
        }
    }
}
