using System.Collections.Generic;
using Game;
using Unity.Entities;

namespace Transit_Scope.code
{
    // 交通流量统计门面：持有统计管线实例，对外暴露当前快照和道路边权重，供 Overlay 渲染使用
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial class TrafficFlowSystem : GameSystemBase
    {
        // 统计管线实例，封装核心统计逻辑
        private RouteStatisticsPipeline m_Pipeline;

        // 当前统计快照，包含目标集、匹配源、聚合桶等完整数据
        internal RouteStatisticsSnapshot CurrentSnapshot { get; private set; }

        // 道路边 → 权重映射（经过该边的 path source 数量），供 OverlaySystem 绘制流量热力颜色
        internal Dictionary<Entity, int> CurrentRouteEdgeWeights { get; } = new();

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

        // 刷新路线统计：对选中实体执行完整分析流程，重建边权重并更新快照
        internal RouteStatisticsSnapshot RefreshRouteStatistics(
            Entity selectedEntity,
            SelectionToolSystem.SelectionKind selectedKind,
            int? selectedIndex = null)
        {
            // 无效实体直接清空统计
            if (selectedEntity == Entity.Null || !EntityManager.Exists(selectedEntity))
            {
                ClearRouteStatistics();
                return null;
            }

            // 通过管线构建新快照
            CurrentSnapshot = m_Pipeline.Build(selectedEntity, selectedKind, selectedIndex);
            // 根据快照中的匹配源重建道路边权重
            RebuildEdgeWeights(CurrentSnapshot);

            Logger.Info(
                $"[RouteStats] Snapshot selected={selectedKind}#{selectedEntity.Index} " +
                $"targets={CurrentSnapshot?.TargetSet?.Count ?? 0} " +
                $"matchedSources={CurrentSnapshot?.MatchedSources?.Count ?? 0} " +
                $"buckets={CurrentSnapshot?.Buckets?.Count ?? 0} " +
                $"overlayEdges={CurrentRouteEdgeWeights.Count}");

            return CurrentSnapshot;
        }

        // 清空路线统计数据和边权重
        internal void ClearRouteStatistics()
        {
            CurrentSnapshot = null;
            CurrentRouteEdgeWeights.Clear();
        }

        // 根据快照中每个匹配源的剩余路径边，汇总计算每条道路边的累积权重
        private void RebuildEdgeWeights(RouteStatisticsSnapshot snapshot)
        {
            CurrentRouteEdgeWeights.Clear();

            if (snapshot == null)
            {
                return;
            }

            for (int sourceIndex = 0; sourceIndex < snapshot.MatchedSources.Count; sourceIndex++)
            {
                MatchedPathSourceRecord source = snapshot.MatchedSources[sourceIndex];
                for (int edgeIndex = 0; edgeIndex < source.RemainingEdges.Count; edgeIndex++)
                {
                    Entity edge = source.RemainingEdges[edgeIndex];
                    if (edge == Entity.Null)
                    {
                        continue;
                    }

                    // 每条边按出现次数累加权重
                    if (CurrentRouteEdgeWeights.TryGetValue(edge, out int weight))
                    {
                        CurrentRouteEdgeWeights[edge] = weight + 1;
                    }
                    else
                    {
                        CurrentRouteEdgeWeights.Add(edge, 1);
                    }
                }
            }
        }
    }
}
