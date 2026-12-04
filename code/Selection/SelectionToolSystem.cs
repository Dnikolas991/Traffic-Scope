using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine.InputSystem;

namespace Transit_Scope.code
{
    // Transit Scope 选择工具
    public partial class SelectionToolSystem : ToolBaseSystem
    {
        public enum State { Default, Selecting }
        public enum SelectionKind { None = 0, Road = 1, Building = 2 }
        private ToolSystem m_GameToolSystem;
        private TrafficRoutesSystem m_TrafficRoutesSystem;
        private State m_State = State.Default;
        private bool m_RestoreVanillaTrafficRoutes;

        // Hover 状态（纯追踪，不创建实体）
        private Entity m_LastRaycastEntity = Entity.Null;
        private Entity m_LastHoverDefinitionTarget = Entity.Null;

        public Entity HoveredEntity { get; private set; } = Entity.Null;
        public SelectionKind HoveredKind { get; private set; } = SelectionKind.None;
        public Entity HoveredSourceEntity { get; private set; } = Entity.Null;
        public Entity SelectedEntity { get; private set; } = Entity.Null;
        public SelectionKind SelectedKind { get; private set; } = SelectionKind.None;
        public Entity SelectedSourceEntity { get; private set; } = Entity.Null;
        public int SelectedIndex { get; private set; } = -1;
        public bool HasNewSelection { get; private set; }
        public bool IsSelecting => m_State == State.Selecting;

        public bool HasConfirmedHoveredTarget =>
            SelectedEntity != Entity.Null &&
            SelectedEntity == HoveredEntity &&
            SelectedKind == HoveredKind;

        public bool ShouldRenderHoverOverlay =>
            IsSelecting && HoveredEntity != Entity.Null && !HasConfirmedHoveredTarget;

        public bool ShouldRenderRoadHoverOverlay =>
            IsSelecting && HoveredEntity != Entity.Null &&
            HoveredKind == SelectionKind.Road && !HasConfirmedHoveredTarget;

        public override string toolID => "ScopeTool";
        

        protected override void OnCreate()
        {
            base.OnCreate();
            m_GameToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_TrafficRoutesSystem = World.GetOrCreateSystemManaged<TrafficRoutesSystem>();

            Enabled = false;
        }

        protected override void OnStartRunning()
        {
            base.OnStartRunning();
            m_State = State.Selecting;
            HideVanillaTrafficRoutes();
            ResetState();
            UpdateNativeSelectionMarker();
            Logger.Info("选择模式已开启。");
        }

        protected override void OnStopRunning()
        {
            base.OnStopRunning();
            m_State = State.Default;
            m_LastRaycastEntity = Entity.Null;
            m_LastHoverDefinitionTarget = Entity.Null;
            RestoreVanillaTrafficRoutesVisibility();
            ResetState();
            UpdateNativeSelectionMarker();
            Logger.Info("选择模式已关闭。");
        }

        public override PrefabBase GetPrefab() => null;
        public override bool TrySetPrefab(PrefabBase prefab) => false;

        public void EnableSelectionMode()
        {
            if (m_GameToolSystem == null) return;
            m_LastRaycastEntity = Entity.Null;
            m_LastHoverDefinitionTarget = Entity.Null;
            ResetState();
            if (m_GameToolSystem.activeTool != this)
            {
                m_GameToolSystem.selected = Entity.Null;
                m_GameToolSystem.activeTool = this;
            }
            UpdateNativeSelectionMarker();
        }

        public void DisableSelectionMode()
        {
            if (m_GameToolSystem == null) return;
            ResetState();
            if (m_GameToolSystem.activeTool == this)
            {
                m_GameToolSystem.selected = Entity.Null;
                m_GameToolSystem.activeTool = m_DefaultToolSystem;
            }
            UpdateNativeSelectionMarker();
        }

        // ════════════════════ 选择操作 ════════════════════

        public void ConfirmHoveredTarget()
        {
            if (!IsValidSelection(HoveredEntity, HoveredKind)) return;

            if (SelectedEntity != Entity.Null &&
                SelectedEntity == HoveredEntity &&
                SelectedKind == HoveredKind)
            {
                ClearSelectionInternal();
                Logger.Info("已取消当前锁定对象。");
                return;
            }

            SelectedEntity = HoveredEntity;
            SelectedKind = HoveredKind;
            SelectedSourceEntity = HoveredSourceEntity;
            HasNewSelection = true;
            m_LastHoverDefinitionTarget = Entity.Null;
            UpdateNativeSelectionMarker();
            SelectedIndex = m_GameToolSystem?.selectedIndex ?? -1;

            if (SelectedKind == SelectionKind.Road)
                Logger.Info($"已锁定道路或轨道 #{SelectedEntity.Index}");
            else if (SelectedKind == SelectionKind.Building)
                Logger.Info($"已锁定建筑 #{SelectedEntity.Index}");
        }

        public void ClearSelection() => ClearSelectionInternal();
        public void ClearNewSelectionFlag() => HasNewSelection = false;
        

        public override void InitializeRaycast()
        {
            base.InitializeRaycast();

            // 原版 DefaultToolSystem.InitializeRaycast() 的配置
            m_ToolRaycastSystem.typeMask = TypeMask.StaticObjects | TypeMask.MovingObjects | TypeMask.Net;
            m_ToolRaycastSystem.raycastFlags |=
                RaycastFlags.OutsideConnections |
                RaycastFlags.Decals |
                RaycastFlags.BuildingLots;
            // 道路检测层（保留我们的道路检测能力）
            m_ToolRaycastSystem.netLayerMask =
                Layer.Road | Layer.PublicTransportRoad | Layer.Pathway |
                Layer.TrainTrack | Layer.SubwayTrack | Layer.TramTrack;
            m_ToolRaycastSystem.iconLayerMask = IconLayerMask.Default;
            m_ToolRaycastSystem.utilityTypeMask = UtilityTypes.None;
        }
        
        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            if (m_FocusChanged) return inputDeps;
            if (m_GameToolSystem == null || m_GameToolSystem.activeTool != this) return inputDeps;

            HasNewSelection = false;
            inputDeps = UpdateHover(inputDeps);
            // 从 m_LastRaycastEntity 同步悬停状态到公开属性
            UpdateHoveredTarget();

            if (SelectedEntity != Entity.Null && !EntityManager.Exists(SelectedEntity))
                ClearSelectionInternal();

            UpdateNativeSelectionMarker();

            if (CanAcceptSceneClick() && Mouse.current != null &&
                Mouse.current.leftButton.wasPressedThisFrame)
                ConfirmHoveredTarget();

            if (CanAcceptSceneClick() && Mouse.current != null &&
                Mouse.current.rightButton.wasPressedThisFrame)
                ClearSelectionInternal();

            return inputDeps;
        }

        private bool CanAcceptSceneClick()
        {
            if (m_State != State.Selecting) return false;
            return IsSceneRaycastEnabled();
        }

        private bool IsSceneRaycastEnabled()
        {
            return (m_ToolRaycastSystem.raycastFlags &
                    (RaycastFlags.DebugDisable | RaycastFlags.UIDisable)) == 0;
        }
        

        // 纯状态追踪——不创建实体，由 OverlaySystem 负责绘制高亮
        private JobHandle UpdateHover(JobHandle inputDeps)
        {
            if (!IsSceneRaycastEnabled() || !GetRaycastResult(out Entity entity, out _)
                || entity == Entity.Null
                || EntityManager.HasComponent<Deleted>(entity))
            {
                m_LastRaycastEntity = Entity.Null;
                m_LastHoverDefinitionTarget = Entity.Null;
                return inputDeps;
            }

            m_LastRaycastEntity = entity;
            Entity target = IsBuilding(entity) || IsRoad(entity) ? entity : Entity.Null;

            if (target == m_LastHoverDefinitionTarget)
                return inputDeps;

            m_LastHoverDefinitionTarget = target;
            return inputDeps;
        }

        // ════════════════════ 射线结果获取（使用 result.m_Owner） ════════════════════

        // 重写基类方法：使用 RaycastResult.m_Owner 而非原始命中实体。
        // ToolRaycastSystem 已经在内部通过 Owner 链（Owner→Attached→Target 等）
        // 将命中解析为顶层父实体，存储在 result.m_Owner 中。
        private new bool GetRaycastResult(out Entity entity, out RaycastHit hit)
        {
            if (m_ToolRaycastSystem.GetRaycastResult(out RaycastResult result))
            {
                entity = result.m_Owner;
                hit = result.m_Hit;
                return entity != Entity.Null;
            }
            entity = Entity.Null;
            hit = default;
            return false;
        }
        


        // ════════════════════ 选中与悬停状态 ════════════════════

        private void UpdateNativeSelectionMarker()
        {
            if (m_GameToolSystem == null) return;
            m_GameToolSystem.selected = SelectedSourceEntity != Entity.Null
                ? SelectedSourceEntity : SelectedEntity;
        }

        private void ResetState()
        {
            HoveredEntity = Entity.Null;
            HoveredKind = SelectionKind.None;
            HoveredSourceEntity = Entity.Null;
            SelectedEntity = Entity.Null;
            SelectedKind = SelectionKind.None;
            SelectedSourceEntity = Entity.Null;
            SelectedIndex = -1;
            HasNewSelection = false;
        }

        private void ClearSelectionInternal()
        {
            ResetState();
            UpdateNativeSelectionMarker();
        }
        

        // 每帧从 m_LastRaycastEntity 同步悬停状态到公开属性
        private void UpdateHoveredTarget()
        {
            HoveredEntity = Entity.Null;
            HoveredKind = SelectionKind.None;
            HoveredSourceEntity = Entity.Null;

            if (m_LastRaycastEntity == Entity.Null || !EntityManager.Exists(m_LastRaycastEntity))
                return;

            if (IsRoad(m_LastRaycastEntity))
            {
                HoveredEntity = m_LastRaycastEntity;
                HoveredKind = SelectionKind.Road;
                HoveredSourceEntity = m_LastRaycastEntity;
            }
            else if (IsBuilding(m_LastRaycastEntity))
            {
                HoveredEntity = m_LastRaycastEntity;
                HoveredKind = SelectionKind.Building;
                HoveredSourceEntity = m_LastRaycastEntity;
            }
        }

        private bool IsValidSelection(Entity entity, SelectionKind kind) => kind switch
        {
            SelectionKind.Road => IsRoad(entity),
            SelectionKind.Building => IsBuilding(entity),
            _ => false
        };

        private bool IsRoad(Entity entity) =>
            entity != Entity.Null && EntityManager.Exists(entity) &&
            EntityManager.HasComponent<Edge>(entity);

        private bool IsBuilding(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.Exists(entity)) return false;
            if (EntityManager.HasComponent<Edge>(entity)) return false;
            return EntityManager.HasComponent<PrefabRef>(entity) &&
                   (EntityManager.HasComponent<Game.Buildings.Building>(entity) ||
                    EntityManager.HasComponent<Game.Objects.Transform>(entity));
        }

        // ════════════════════ 交通路线可见性 ════════════════════

        private void HideVanillaTrafficRoutes()
        {
            if (m_TrafficRoutesSystem == null) return;
            m_RestoreVanillaTrafficRoutes = m_TrafficRoutesSystem.routesVisible;
            m_TrafficRoutesSystem.routesVisible = false;
        }

        private void RestoreVanillaTrafficRoutesVisibility()
        {
            if (m_TrafficRoutesSystem == null) { m_RestoreVanillaTrafficRoutes = false; return; }
            if (m_RestoreVanillaTrafficRoutes) m_TrafficRoutesSystem.routesVisible = true;
            m_RestoreVanillaTrafficRoutes = false;
        }
    }
}
