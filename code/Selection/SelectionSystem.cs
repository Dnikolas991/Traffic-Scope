using Game;
using Unity.Entities;

namespace Transit_Scope.code
{
    // 选择驱动系统：监听选择变更，协调统计刷新，并将快照推送给表现层
    public partial class SelectionSystem : GameSystemBase
    {
        // 统计刷新间隔（帧数），避免每帧重复计算
        private const int RefreshIntervalFrames = 30;

        // 依赖的子系统引用
        private SelectionToolSystem m_ToolSystem;
        private UIBridgeSystem m_UISystem;
        private TrafficFlowSystem m_FlowSystem;

        // 上次分析的选择状态，用于判断是否需要重新统计
        private Entity m_LastAnalyzedEntity = Entity.Null;
        private SelectionToolSystem.SelectionKind m_LastAnalyzedKind = SelectionToolSystem.SelectionKind.None;
        // 距离下次刷新的剩余帧数
        private int m_FramesUntilNextRefresh;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_ToolSystem = World.GetOrCreateSystemManaged<SelectionToolSystem>();
            m_UISystem = World.GetOrCreateSystemManaged<UIBridgeSystem>();
            m_FlowSystem = World.GetOrCreateSystemManaged<TrafficFlowSystem>();

            Logger.Info("SelectionSystem 已切换为原版式线路统计刷新逻辑。");
        }

        protected override void OnUpdate()
        {
            // 优先使用 source entity 作为分析起点，保证统计与游戏数据一致
            Entity selectedEntity = m_ToolSystem.SelectedEntity;
            Entity sourceEntity = m_ToolSystem.SelectedSourceEntity != Entity.Null ? m_ToolSystem.SelectedSourceEntity : selectedEntity;
            SelectionToolSystem.SelectionKind selectedKind = m_ToolSystem.SelectedKind;
            bool hasNewSelection = m_ToolSystem.HasNewSelection;

            // 无效选择：清除所有表现状态并返回
            if (selectedEntity == Entity.Null ||
                selectedKind == SelectionToolSystem.SelectionKind.None ||
                !EntityManager.Exists(selectedEntity))
            {
                ClearPresentationState();
                m_ToolSystem.ClearNewSelectionFlag();
                return;
            }

            // 判断是否需要刷新：新选择或选择变更
            bool selectionChanged =
                hasNewSelection ||
                sourceEntity != m_LastAnalyzedEntity ||
                selectedKind != m_LastAnalyzedKind;

            // 未变更且未到刷新间隔则递减计数器
            if (!selectionChanged && m_FramesUntilNextRefresh > 0)
            {
                m_FramesUntilNextRefresh--;
                m_ToolSystem.ClearNewSelectionFlag();
                return;
            }

            // 执行统计刷新
            RouteStatisticsSnapshot snapshot = m_FlowSystem.RefreshRouteStatistics(sourceEntity, selectedKind, m_ToolSystem.SelectedIndex);
            m_ToolSystem.ClearNewSelectionFlag();

            // 记录本次分析的状态，重置刷新间隔
            m_LastAnalyzedEntity = sourceEntity;
            m_LastAnalyzedKind = selectedKind;
            m_FramesUntilNextRefresh = RefreshIntervalFrames;

            Logger.Info(
                $"[RouteStats] Selection refresh selected={selectedKind} display=#{selectedEntity.Index} source=#{sourceEntity.Index} " +
                $"snapshot={(snapshot != null ? "ok" : "null")}");

            // 统计快照为空时清除表现
            if (snapshot == null)
            {
                ClearPresentationState();
                return;
            }

            // 将快照转为前端 DTO 并推送
            m_UISystem.PresentStats(RouteStatisticsPanelPayload.FromSnapshot(snapshot));
        }

        // 清除所有表现层状态：重置分析标记、清除流量统计、清空 UI 面板
        private void ClearPresentationState()
        {
            // 如果已经是干净状态，跳过避免重复操作
            bool alreadyCleared =
                m_LastAnalyzedEntity == Entity.Null &&
                m_LastAnalyzedKind == SelectionToolSystem.SelectionKind.None &&
                m_FlowSystem.CurrentSnapshot == null &&
                !m_UISystem.HasStats;

            if (alreadyCleared)
            {
                return;
            }

            m_LastAnalyzedEntity = Entity.Null;
            m_LastAnalyzedKind = SelectionToolSystem.SelectionKind.None;
            m_FramesUntilNextRefresh = 0;

            m_FlowSystem.ClearRouteStatistics();
            m_UISystem.ClearStats();
        }
    }
}
