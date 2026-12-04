using Game;
using Unity.Entities;

namespace Transit_Scope.code
{
    // Shares one selection snapshot between the panel and the map.
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial class TrafficFlowSystem : GameSystemBase
    {
        // 统计管线实例，封装核心统计逻辑
        private RouteStatisticsPipeline m_Pipeline;

        // 当前统计快照，包含目标集、匹配源、聚合桶等完整数据
        internal RouteStatisticsSnapshot CurrentSnapshot { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Pipeline = new RouteStatisticsPipeline(this);
            Logger.Info("TrafficFlowSystem 已切换为原版式线路流量统计管线。");
        }

        protected override void OnUpdate()
        {
            // 刷新由 SelectionSystem 驱动，此处不自行触发
        }

        private System.Collections.Generic.IEnumerator<int> m_Work;
        private RouteStatisticsSnapshot m_Pending;
        private readonly double[] m_Cost = new double[3];
        private double m_MaxSlice;
        internal bool IsScanning => m_Work != null;

        internal void Begin(RouteStatisticsSelectionContext selection)
        {
            m_Pending = new RouteStatisticsSnapshot { Context = selection };
            m_Work = m_Pipeline.Scan(selection, m_Pending).GetEnumerator();
            System.Array.Clear(m_Cost, 0, m_Cost.Length);
            m_MaxSlice = 0;
        }

        internal bool Advance(bool firstResult)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            double previous = 0;
            do
            {
                bool more = m_Work.MoveNext();
                double now = timer.Elapsed.TotalMilliseconds;
                m_Cost[more ? m_Work.Current : 2] += now - previous;
                previous = now;
                m_MaxSlice = System.Math.Max(m_MaxSlice, now);
                if (!more)
                {
                    m_Work.Dispose();
                    m_Work = null;
                    CurrentSnapshot = m_Pending;
                    m_Pending = null;
                    Logger.Info($"[RouteStats] matched={CurrentSnapshot.MatchedSources.Count} bands={CurrentSnapshot.OverlayBands.Count} " +
                        $"reusedGroups={CurrentSnapshot.ReusedGroups} rebuiltGroups={CurrentSnapshot.RebuiltGroups} " +
                        $"reusedLanes={CurrentSnapshot.ReusedLanes} rebuiltLanes={CurrentSnapshot.RebuiltLanes} " +
                        $"scanMs={m_Cost[0]:F1} pathsMs={m_Cost[1]:F1} geometryMs={m_Cost[2]:F1} maxSliceMs={m_MaxSlice:F1}");
                    return true;
                }
            } while (firstResult || previous < 2.0);
            return false;
        }

        internal void CancelPendingScan()
        {
            m_Work?.Dispose();
            m_Work = null;
            m_Pending = null;
            m_Pipeline.Reset();
        }

        internal void ClearRouteStatistics()
        {
            CancelPendingScan();
            CurrentSnapshot = null;
        }

        protected override void OnDestroy()
        {
            ClearRouteStatistics();
            base.OnDestroy();
        }
    }
}
