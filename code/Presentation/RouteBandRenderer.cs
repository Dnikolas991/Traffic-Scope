using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Colossal.Mathematics;
using Game.Prefabs;
using Game.Rendering;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Transit_Scope.code
{
    // The vanilla route material reads this structured buffer for each mesh instance.
    internal sealed class RouteBandRenderer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Segment
        {
            public float4x4 Curve;
            public float3 Position, SizeFactor;
            public float2 Opacity, DividedOpacity;
            public float Broken;
        }

        private sealed class Batch : IDisposable
        {
            public readonly List<Segment> Segments = new();
            public readonly List<Segment> Originals = new();
            public readonly List<RouteBand> Bands = new();
            // Geometry and clipping are cached independently of the material's arrow distance.
            private readonly List<Segment> m_Clipped = new();
            private readonly HashSet<int> m_Dirty = new(), m_Pages = new();
            private readonly List<int> m_SortedPages = new();
            private readonly Dictionary<(RouteTrack, int), List<int>> m_ByStep = new();
            private readonly List<int> m_Heads = new();
            private const int PageSize = 32;
            private int m_PhaseTick = -1;
            public readonly HashSet<RouteTrack> Tracks = new();
            public Material Material;

            public void Reset()
            {
                foreach (var track in Tracks) track.ClearWalkingBands();
                Tracks.Clear();
                Segments.Clear();
                Originals.Clear();
                Bands.Clear();
                m_Clipped.Clear();
                m_Dirty.Clear();
                m_Pages.Clear();
                m_ByStep.Clear();
                m_Heads.Clear();
                m_PhaseTick = -1;
            }

            public void MarkMoved(RouteTrack track, int before, int after)
            {
                int start = math.max(0, math.min(before, after) - 1);
                int end = math.min(track.Steps.Count - 1, math.max(before, after));
                for (int step = start; step <= end; step++)
                    if (m_ByStep.TryGetValue((track, step), out var indices))
                        foreach (int i in indices) m_Dirty.Add(i);
            }

            public ComputeBuffer Buffer, Args;
            public Bounds Bounds;
            private Bounds m_StaticBounds;
            private bool m_HasStaticBounds;
            public float Period;
            private int m_LastFrame = -1;

            public void Add(RouteBand band)
            {
                var curve = band.Curve;
                var center = (curve.a + curve.d) * 0.5f;
                float start = band.Start.Distance;
                // At a merge or on a loop use the nearest equivalent repeat at the far joint.
                float end = band.End.Distance;
                end += Period * math.round((start + band.Length - end) / Period);
                if (end <= start && band.Length > 0f) end += Period;
                float scale = (end - start) / math.max(0.0001f, band.Length);
                var w = new float4(start, start + scale * math.distance(curve.a, curve.b),
                    end - scale * math.distance(curve.c, curve.d), end);
                int index = Bands.Count;
                Bands.Add(band);
                foreach (var visit in band.Visits)
                {
                    if (!m_ByStep.TryGetValue(visit, out var indices)) m_ByStep.Add(visit, indices = new List<int>());
                    indices.Add(index);
                    Tracks.Add(visit.Track);
                    if (band.Kind == RouteVisualizationKind.Human && !band.Connector) visit.Track.RegisterWalkingBand(visit.Index, band);
                }
                if (band.WalkingHead != null) { m_Heads.Add(index); Tracks.Add(band.WalkingHead); }
                m_Dirty.Add(index);
                var segment = new Segment
                {
                    Curve = new float4x4(new float4(curve.a - center, w.x), new float4(curve.b - center, w.y),
                        new float4(curve.c - center, w.z), new float4(curve.d - center, w.w)),
                    Position = center,
                    SizeFactor = new float3(band.Start.Width, band.Width, band.End.Width),
                    Opacity = band.Start.Bands.Count == 1 && band.End.Bands.Count == 1 ? new float2(1f)
                        : new float2(band.Start.Bands.Count > 1 ? 1f : 0f, band.End.Bands.Count > 1 ? 1f : 0f),
                    DividedOpacity = new float2(1f)
                };
                Originals.Add(segment);
                m_Clipped.Add(segment);
                Segments.Add(segment);
                if (Segments.Count == 1) m_HasStaticBounds = false;
                if (band.WalkingHead != null) return;
                if (!m_HasStaticBounds) m_StaticBounds = new Bounds(center, Vector3.zero);
                m_HasStaticBounds = true;
                m_StaticBounds.Encapsulate((Vector3)curve.a);
                m_StaticBounds.Encapsulate((Vector3)curve.b);
                m_StaticBounds.Encapsulate((Vector3)curve.c);
                m_StaticBounds.Encapsulate((Vector3)curve.d);
            }

            public void Upload(Mesh mesh)
            {
                if (Buffer == null || Buffer.count < Segments.Count)
                {
                    Buffer?.Release();
                    Buffer = new ComputeBuffer(math.ceilpow2(Segments.Count), Marshal.SizeOf<Segment>());
                    Material.SetBuffer("colossal_RouteSegmentBuffer", Buffer);
                }
                if (Args == null) Args = new ComputeBuffer(1, 5 * sizeof(uint), ComputeBufferType.IndirectArguments);
                Args.SetData(new uint[] { mesh.GetIndexCount(0), (uint)Segments.Count, mesh.GetIndexStart(0), mesh.GetBaseVertex(0), 0 });
                m_LastFrame = -1;
            }

            public void Animate(float seconds)
            {
                if (m_LastFrame == Time.frameCount) return;
                m_LastFrame = Time.frameCount;
                // Translate the material's distance coordinates one repeat every four seconds.
                int tick = (int)math.floor(seconds * 12f);
                bool phaseChanged = tick != m_PhaseTick;
                m_PhaseTick = tick;
                float phase = (tick % 48) * (Period / 48f);
                foreach (int i in m_Heads) m_Dirty.Add(i);
                Bounds = m_StaticBounds;
                bool hasBounds = m_HasStaticBounds;
                foreach (int i in m_Dirty)
                {
                    Segment segment = Originals[i];
                    var head = Bands[i].WalkingHead;
                    float t;
                    if (head == null) t = Bands[i].GetConsumed();
                    else if (head.TryWalkingSegment(out var a, out var d, out var endDistance))
                    {
                        segment.Position = (a + d) * 0.5f;
                        var first = new float4(a - segment.Position, endDistance - math.distance(a, d));
                        var last = new float4(d - segment.Position, endDistance);
                        segment.Curve = new float4x4(first, math.lerp(first, last, 1f / 3), math.lerp(first, last, 2f / 3), last);
                        if (!hasBounds) Bounds = new Bounds(a, Vector3.zero);
                        hasBounds = true;
                        Bounds.Encapsulate((Vector3)a);
                        Bounds.Encapsulate((Vector3)d);
                        t = 0f;
                    }
                    else t = 1f;
                    if (t >= 1f)
                    {
                        segment.SizeFactor = 0f;
                        segment.Opacity = 0f;
                        segment.Curve.c0 = segment.Curve.c1 = segment.Curve.c2 = segment.Curve.c3;
                    }
                    else if (t > 0f)
                    {
                        // Split XYZ and the arrow distance together so clipping cannot restart the texture.
                        var c = segment.Curve;
                        var ab = math.lerp(c.c0, c.c1, t);
                        var bc = math.lerp(c.c1, c.c2, t);
                        var cd = math.lerp(c.c2, c.c3, t);
                        var abc = math.lerp(ab, bc, t);
                        var bcd = math.lerp(bc, cd, t);
                        segment.Curve = new float4x4(math.lerp(abc, bcd, t), bcd, cd, c.c3);
                        if (segment.Opacity.y > 0f) segment.Opacity.x = 0f;
                    }
                    m_Clipped[i] = segment;
                    if (!phaseChanged) m_Pages.Add(i / PageSize);
                }
                Bounds.Expand(16f);
                if (phaseChanged) UploadRange(0, Segments.Count, phase);
                else if (m_Pages.Count > 0)
                {
                    m_SortedPages.Clear();
                    m_SortedPages.AddRange(m_Pages);
                    m_SortedPages.Sort();
                    for (int p = 0; p < m_SortedPages.Count; p++)
                    {
                        int start = m_SortedPages[p] * PageSize;
                        while (p + 1 < m_SortedPages.Count && m_SortedPages[p + 1] == m_SortedPages[p] + 1) p++;
                        int end = math.min(Segments.Count, (m_SortedPages[p] + 1) * PageSize);
                        UploadRange(start, end - start, phase);
                    }
                }
                m_Dirty.Clear();
                m_Pages.Clear();
            }

            private void UploadRange(int start, int count, float phase)
            {
                for (int i = start; i < start + count; i++)
                {
                    Segment segment = m_Clipped[i];
                    segment.Curve.c0.w -= phase;
                    segment.Curve.c1.w -= phase;
                    segment.Curve.c2.w -= phase;
                    segment.Curve.c3.w -= phase;
                    Segments[i] = segment;
                }
                Buffer.SetData(Segments, start, start, count);
            }

            public void Dispose()
            {
                Buffer?.Release();
                Args?.Release();
                if (Material != null) UnityEngine.Object.Destroy(Material);
            }
        }

        private readonly Batch[] m_Batches = new Batch[RouteVisualizationKinds.Ordered.Length];
        private Mesh m_Mesh;
        private RouteStatisticsSnapshot m_Snapshot;
        private readonly HashSet<RouteTrack> m_Tracks = new();

        private readonly List<RouteBand>[] m_Desired = new List<RouteBand>[RouteVisualizationKinds.Ordered.Length];
        private readonly List<float> m_FrameSamples = new(256);
        private double m_RenderCpuMs;
        private int m_LastSampleFrame = -1;

        public void UpdatePositions(EntityManager entities, RenderingSystem rendering)
        {
            foreach (var track in m_Tracks)
            {
                int cursor = track.Cursor;
                float laneT = track.LaneT;
                var position = track.Position;
                bool indexed = track.OnIndexedLane;
                track.Update(entities, rendering);
                if (cursor != track.Cursor || laneT != track.LaneT || indexed != track.OnIndexedLane || !position.Equals(track.Position))
                    m_Batches[(int)track.Kind]?.MarkMoved(track, cursor, track.Cursor);
            }
        }

        public RouteBandRenderer() => RenderPipelineManager.beginContextRendering += Render;

        public void Clear()
        {
            if (m_Snapshot == null) return;
            foreach (var batch in m_Batches)
            {
                batch?.Reset();
            }
            m_Snapshot = null;
            foreach (var list in m_Desired) list?.Clear();
            m_FrameSamples.Clear();
            m_RenderCpuMs = 0;
            m_Tracks.Clear();
        }

        public void SetSnapshot(RouteStatisticsSnapshot snapshot, RouteConfigurationData config, PrefabSystem prefabs)
        {
            if (snapshot == m_Snapshot) return;
            if (snapshot.GeometryRevision != null && snapshot.GeometryRevision == m_Snapshot?.GeometryRevision)
            {
                m_Snapshot = snapshot;
                return;
            }
            m_Snapshot = snapshot;
            m_Tracks.Clear();
            foreach (var list in m_Desired) list?.Clear();
            foreach (var band in snapshot.OverlayBands)
            {
                var wanted = m_Desired[(int)band.Kind] ??= new List<RouteBand>();
                wanted.Add(band);
            }
            foreach (var kind in RouteVisualizationKinds.Ordered)
            {
                int index = (int)kind;
                var wanted = m_Desired[index];
                var batch = m_Batches[index];
                if (wanted == null || wanted.Count == 0) { batch?.Reset(); continue; }
                bool same = batch != null && wanted.Count == batch.Bands.Count;
                for (int i = 0; same && i < wanted.Count; i++) same = wanted[i] == batch.Bands[i];
                if (!same)
                {
                    if (batch == null)
                    {
                        Entity prefab = RouteOverlayBuilder.GetPrefab(config, kind);
                        if (!prefabs.TryGetPrefab<RoutePrefab>(prefab, out var route) || route.m_Material == null) continue;
                        batch = m_Batches[index] = new Batch
                        {
                            Material = new Material(route.m_Material),
                            Period = math.max(0.1f, route.m_SegmentLength)
                        };
                        Color color = OverlayColors.RouteColor(kind);
                        color.a = 128f / 255f;
                        batch.Material.SetColor("colossal_RouteColor", color);
                        batch.Material.SetVector("colossal_RouteSize", new Vector4(0.5f, 0.125f, batch.Period, 0f));
                    }
                    batch.Reset();
                    foreach (var band in wanted) batch.Add(band);
                    if (m_Mesh == null) m_Mesh = BuildMesh();
                    batch.Upload(m_Mesh);
                }
                m_Tracks.UnionWith(batch.Tracks);
            }
        }

        private void Render(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (m_Snapshot == null || m_Mesh == null) return;
            long begin = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var batch in m_Batches)
            {
                if (batch == null || batch.Segments.Count == 0) continue;
                batch.Animate(Time.time);
                foreach (var camera in cameras)
                    if (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView)
                        Graphics.DrawMeshInstancedIndirect(m_Mesh, 0, batch.Material, batch.Bounds, batch.Args,
                            0, null, ShadowCastingMode.Off, false, 0, camera);
            }
            m_RenderCpuMs += (System.Diagnostics.Stopwatch.GetTimestamp() - begin) * 1000.0 /
                System.Diagnostics.Stopwatch.Frequency;
            if (m_LastSampleFrame == Time.frameCount) return;
            m_LastSampleFrame = Time.frameCount;
            m_FrameSamples.Add(Time.unscaledDeltaTime * 1000f);
            if (m_FrameSamples.Count == 256)
            {
                m_FrameSamples.Sort();
                Logger.Info($"[RoutePerf] frames=256 frameP95Ms={m_FrameSamples[243]:F1} frameMaxMs={m_FrameSamples[255]:F1} " +
                    $"renderSubmitMeanMs={m_RenderCpuMs / 256:F2}");
                m_FrameSamples.Clear();
                m_RenderCpuMs = 0;
            }
        }

        // Two open strips are the route shader's horizontal and vertical input surfaces.
        private static Mesh BuildMesh()
        {
            const int steps = 16;
            var vertices = new List<Vector3>();
            var uv = new List<Vector2>();
            var indices = new List<int>();
            for (int axis = 0; axis < 2; axis++)
            {
                for (int i = 0; i <= steps; i++)
                {
                    float t = (float)i / steps;
                    int first = vertices.Count;
                    for (int side = -1; side <= 1; side += 2)
                    {
                        vertices.Add(axis == 0 ? new Vector3(side, 0, t) : new Vector3(0, side, t));
                        uv.Add(new Vector2(axis, t));
                    }
                    if (i == 0) continue;
                    indices.AddRange(new[] { first - 2, first - 1, first, first, first - 1, first + 1 });
                }
            }
            var mesh = new Mesh { name = "Transit Scope route strips" };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uv);
            mesh.SetTriangles(indices, 0);
            return mesh;
        }

        public void Dispose()
        {
            RenderPipelineManager.beginContextRendering -= Render;
            foreach (var batch in m_Batches) batch?.Dispose();
            if (m_Mesh != null) UnityEngine.Object.Destroy(m_Mesh);
        }
    }
}
