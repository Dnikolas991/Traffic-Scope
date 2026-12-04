using Colossal.UI.Binding;
using Game.UI;
using Unity.Entities;

namespace Transit_Scope.code
{
    // 前后端桥接系统：负责绑定管理、模式控制，以及统计面板数据的序列化推送
    public partial class UIBridgeSystem : UISystemBase
    {
        // Coui 值绑定：控制 Transit Scope 模式激活状态
        private ValueBinding<bool> m_ActiveBinding;
        // Coui 值绑定：告知前端是否有统计数据
        private ValueBinding<bool> m_HasStatsBinding;
        // Coui 值绑定：推送统计面板 JSON
        private ValueBinding<string> m_StatsJsonBinding;

        // 选择工具系统引用
        private SelectionToolSystem m_SelectionToolSystem;

        // 选择模式是否激活
        public bool IsActive => m_ActiveBinding.value;
        // 当前是否有统计数据在显示
        internal bool HasStats => m_HasStatsBinding?.value ?? false;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_SelectionToolSystem = World.GetOrCreateSystemManaged<SelectionToolSystem>();

            // 注册 Coui 值绑定
            AddBinding(m_ActiveBinding = new ValueBinding<bool>("transitScope", "isActive", false));
            AddBinding(m_HasStatsBinding = new ValueBinding<bool>("transitScope", "hasStats", false));
            AddBinding(m_StatsJsonBinding = new ValueBinding<string>("transitScope", "statsJson", string.Empty));

            // 注册前端触发绑定：toggle 切换模式开关，confirm 确认当前悬停
            AddBinding(new TriggerBinding<bool>("transitScope", "toggle", OnToggleMode));
            AddBinding(new TriggerBinding("transitScope", "confirm", OnConfirmSelection));

            SyncBindings();
            Logger.Info("UIBridgeSystem 已启动，前后端绑定已建立。");
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            SyncBindings();
        }

        // 前端 toggle 回调：切换 Transit Scope 选择模式
        private void OnToggleMode(bool active)
        {
            if (m_ActiveBinding.value == active)
            {
                return;  // 状态未变则跳过
            }

            m_ActiveBinding.Update(active);

            if (active)
            {
                m_SelectionToolSystem.EnableSelectionMode();
            }
            else
            {
                m_SelectionToolSystem.DisableSelectionMode();
                ClearStats();  // 关闭模式时清空统计面板
            }

            SyncBindings();
        }

        // 前端 confirm 回调：确认当前悬停目标为选中
        private void OnConfirmSelection()
        {
            if (!m_ActiveBinding.value)
            {
                return;
            }

            m_SelectionToolSystem.ConfirmHoveredTarget();
            SyncBindings();
        }

        // 同步绑定状态：保持 UI 绑定与选择工具的状态一致，无选中时自动清空面板
        private void SyncBindings()
        {
            if (m_SelectionToolSystem == null)
            {
                return;
            }

            m_ActiveBinding.Update(m_SelectionToolSystem.IsSelecting);

            // 选择工具已无选中实体但面板仍有数据时，自动清空
            if (m_SelectionToolSystem.SelectedEntity == Entity.Null && m_HasStatsBinding.value)
            {
                ClearStats();
            }
        }

        // 向前端推送统计面板数据（JSON 序列化）
        private RouteStatisticsPanelPayload m_LastStats;

        internal void PresentStats(RouteStatisticsPanelPayload stats)
        {
            if (stats == null)
            {
                ClearStats();
                return;
            }

            if (m_LastStats != null && stats.Buckets.Count == m_LastStats.Buckets.Count)
            {
                bool same = true;
                for (int i = 0; i < stats.Buckets.Count; i++)
                    same &= stats.Buckets[i].SourceCount == m_LastStats.Buckets[i].SourceCount;
                if (same) return;
            }
            m_LastStats = stats;
            m_HasStatsBinding.Update(true);
            string json = stats.ToJson();
            m_StatsJsonBinding.Update(json);

            Logger.Info(
                $"[RouteStats] PresentStats selected={stats.SelectedKind}#{stats.SelectedEntityIndex} " +
                $"targets={stats.TargetCount} matchedSources={stats.MatchedSourceCount} " +
                $"buckets={stats.Buckets.Count} jsonLength={json.Length}");
        }

        // 清空当前统计显示（仅在有数据时执行，避免重复触发）
        internal void ClearStats()
        {
            if (!m_HasStatsBinding.value && string.IsNullOrEmpty(m_StatsJsonBinding.value))
            {
                return;
            }

            m_LastStats = null;
            m_HasStatsBinding.Update(false);
            m_StatsJsonBinding.Update(string.Empty);
        }
    }
}
