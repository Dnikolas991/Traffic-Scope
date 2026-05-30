using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine.InputSystem;

namespace Transit_Scope.code
{
    // Transit Scope 选择工具：使用原版 ToolBaseSystem 射线结果，仅维护模组自己的确认与展示状态
    public partial class SelectionToolSystem : ToolBaseSystem
    {
        // 工具状态：默认态或选择态
        public enum State
        {
            Default,
            Selecting
        }

        // 选择类型：无 / 道路或轨道 / 建筑
        public enum SelectionKind
        {
            None = 0,
            Road = 1,
            Building = 2
        }

        // 原版工具系统引用
        private ToolSystem m_GameToolSystem;
        // 原版交通路线系统引用，用于控制路线可见性
        private TrafficRoutesSystem m_TrafficRoutesSystem;
        // 当前工具状态
        private State m_State = State.Default;
        // 记录进入选择模式前是否已打开原版交通路线，用于退出时恢复
        private bool m_OpenedVanillaTrafficRoutes;
        private readonly List<Entity> m_HighlightedBuildingEntities = new();

        // 当前悬停的原版射线结果实体（道路边或建筑实体）
        public Entity HoveredEntity { get; private set; } = Entity.Null;
        // 当前悬停的类型（道路 / 建筑 / 无）
        public SelectionKind HoveredKind { get; private set; } = SelectionKind.None;
        // 当前悬停的原版射线结果实体，供统计管线使用
        public Entity HoveredSourceEntity { get; private set; } = Entity.Null;

        // 当前确认选中的原版射线结果实体
        public Entity SelectedEntity { get; private set; } = Entity.Null;
        // 当前确认选中的类型
        public SelectionKind SelectedKind { get; private set; } = SelectionKind.None;
        // 当前确认选中的原版射线结果实体，供统计管线作为分析起点
        public Entity SelectedSourceEntity { get; private set; } = Entity.Null;
        // 原版工具系统中的当前选中索引
        public int SelectedIndex => m_GameToolSystem?.selectedIndex ?? -1;

        // 本帧是否产生了新的确认选择，供 SelectionSystem 判断是否需要立即刷新统计
        public bool HasNewSelection { get; private set; }

        // 是否处于选择模式
        public bool IsSelecting => m_State == State.Selecting;

        // 当前悬停目标是否已经与确认目标一致（即已锁定），避免重复绘制覆盖层
        public bool HasConfirmedHoveredTarget =>
            SelectedEntity != Entity.Null &&
            SelectedEntity == HoveredEntity &&
            SelectedKind == HoveredKind;

        public bool ShouldRenderHoverOverlay =>
            IsSelecting &&
            HoveredEntity != Entity.Null &&
            !HasConfirmedHoveredTarget;

        public bool ShouldRenderRoadHoverOverlay =>
            IsSelecting &&
            HoveredEntity != Entity.Null &&
            HoveredKind == SelectionKind.Road &&
            !HasConfirmedHoveredTarget;

        // 工具唯一标识符
        public override string toolID => "ScopeTool";

        protected override void OnCreate()
        {
            base.OnCreate();

            m_GameToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_TrafficRoutesSystem = World.GetOrCreateSystemManaged<TrafficRoutesSystem>();
            // 初始禁用，等待 UIBridgeSystem 发出开启指令
            Enabled = false;
        }

        // 工具启动：进入选择模式，确保原版路线可见，重置状态
        protected override void OnStartRunning()
        {
            base.OnStartRunning();

            m_State = State.Selecting;
            EnsureVanillaTrafficRoutesVisible();
            ResetState();
            UpdateNativeSelectionMarker();
            Logger.Info("选择模式已开启。");
        }

        // 工具停止：退出选择模式，清除高亮，恢复原版路线可见性
        protected override void OnStopRunning()
        {
            base.OnStopRunning();

            m_State = State.Default;
            ClearBuildingHighlight();
            RestoreVanillaTrafficRoutesVisibility();
            ResetState();
            UpdateNativeSelectionMarker();
            Logger.Info("选择模式已关闭。");
        }

        // 该工具不关联任何预制体
        public override PrefabBase GetPrefab()
        {
            return null;
        }

        // 该工具不接受外部预制体
        public override bool TrySetPrefab(PrefabBase prefab)
        {
            return false;
        }

        // 由 UIBridgeSystem 调用：激活选择模式，接管原版工具系统
        public void EnableSelectionMode()
        {
            if (m_GameToolSystem == null)
            {
                return;
            }

            ClearBuildingHighlight();
            ResetState();

            // 如果当前活跃工具不是自己，则切换为自身
            if (m_GameToolSystem.activeTool != this)
            {
                m_GameToolSystem.selected = Entity.Null;
                m_GameToolSystem.activeTool = this;
            }

            UpdateNativeSelectionMarker();
        }

        // 由 UIBridgeSystem 调用：停用选择模式，归还原版工具控制权
        public void DisableSelectionMode()
        {
            if (m_GameToolSystem == null)
            {
                return;
            }

            ResetState();

            // 如果当前活跃工具是自己，则归还给默认工具
            if (m_GameToolSystem.activeTool == this)
            {
                m_GameToolSystem.selected = Entity.Null;
                m_GameToolSystem.activeTool = m_DefaultToolSystem;
            }

            UpdateNativeSelectionMarker();
        }

        // 确认当前悬停目标为选中对象；重复点击同一对象则取消选中
        public void ConfirmHoveredTarget()
        {
            if (!IsValidSelection(HoveredEntity, HoveredKind))
            {
                return;
            }

            // 如果已经选中同一实体，则视为取消（toggle 行为）
            if (SelectedEntity != Entity.Null &&
                SelectedEntity == HoveredEntity &&
                SelectedKind == HoveredKind)
            {
                ClearSelectionInternal();
                Logger.Info("已取消当前锁定对象。");
                return;
            }

            // 更新选中状态
            SelectedEntity = HoveredEntity;
            SelectedKind = HoveredKind;
            SelectedSourceEntity = HoveredSourceEntity;
            HasNewSelection = true;

            UpdateNativeSelectionMarker();

            if (SelectedKind == SelectionKind.Road)
            {
                Logger.Info($"已锁定道路或轨道 #{SelectedEntity.Index}");
            }
            else if (SelectedKind == SelectionKind.Building)
            {
                Logger.Info($"已锁定建筑 #{SelectedEntity.Index}");
            }
        }

        // 取消当前选中
        public void ClearSelection()
        {
            ClearSelectionInternal();
        }

        // 清除"新选择"标记，由 SelectionSystem 在消费后调用
        public void ClearNewSelectionFlag()
        {
            HasNewSelection = false;
        }

        // 初始化射线检测参数：使用原版 ToolRaycastSystem，但声明本工具关心道路网络和静态物体
        public override void InitializeRaycast()
        {
            base.InitializeRaycast();

            // 检测地面、高架和地下层
            m_ToolRaycastSystem.collisionMask =
                CollisionMask.OnGround | CollisionMask.Overground;

            // 道路/轨道需要 Net，建筑等静态对象需要 StaticObjects
            m_ToolRaycastSystem.typeMask = TypeMask.Net | TypeMask.StaticObjects;

            // 不启用 SubElements，让原版 ToolRaycastSystem 返回已归一化的父对象。
            m_ToolRaycastSystem.raycastFlags =
                RaycastFlags.Cargo |
                RaycastFlags.Passenger |
                RaycastFlags.EditorContainers;

            // 覆盖所有交通网络层
            m_ToolRaycastSystem.netLayerMask =
                Layer.Road |
                Layer.PublicTransportRoad |
                Layer.Pathway |
                Layer.TrainTrack |
                Layer.SubwayTrack |
                Layer.TramTrack;

            m_ToolRaycastSystem.iconLayerMask = IconLayerMask.None;
            m_ToolRaycastSystem.utilityTypeMask = UtilityTypes.None;
        }

        // 每帧更新：处理悬停、鼠标输入、原生选择标记同步
        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            // 焦点变化时不处理输入
            if (m_FocusChanged)
            {
                return inputDeps;
            }

            // 非活跃工具时不处理
            if (m_GameToolSystem == null || m_GameToolSystem.activeTool != this)
            {
                return inputDeps;
            }

            HasNewSelection = false;
            UpdateHoveredTarget();
            SyncBuildingHighlight();

            // 如果选中的实体已被删除，自动清除选中
            if (SelectedEntity != Entity.Null && !EntityManager.Exists(SelectedEntity))
            {
                ClearSelectionInternal();
            }

            UpdateNativeSelectionMarker();

            // 左键点击：确认选择
            if (CanAcceptSceneClick() && Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame)
            {
                ConfirmHoveredTarget();
            }

            // 右键点击：取消选择
            if (CanAcceptSceneClick() && Mouse.current != null && Mouse.current.rightButton.wasPressedThisFrame)
            {
                ClearSelectionInternal();
            }

            return inputDeps;
        }

        // 判断当前是否可以接受场景点击：必须在选择模式且射线未被 UI 或调试标记禁用
        private bool CanAcceptSceneClick()
        {
            if (m_State != State.Selecting)
            {
                return false;
            }

            if ((m_ToolRaycastSystem.raycastFlags & (RaycastFlags.DebugDisable | RaycastFlags.UIDisable)) != 0)
            {
                return false;
            }

            return true;
        }

        // 将当前确认选中的源实体写回原版工具状态，优先使用 source entity 以保证统计口径一致
        private void UpdateNativeSelectionMarker()
        {
            if (m_GameToolSystem == null)
            {
                return;
            }

            m_GameToolSystem.selected = SelectedSourceEntity != Entity.Null
                ? SelectedSourceEntity
                : SelectedEntity;
        }

        // 重置全部内部选中和悬停状态
        private void ResetState()
        {
            HoveredEntity = Entity.Null;
            HoveredKind = SelectionKind.None;
            HoveredSourceEntity = Entity.Null;
            SelectedEntity = Entity.Null;
            SelectedKind = SelectionKind.None;
            SelectedSourceEntity = Entity.Null;
            HasNewSelection = false;
        }

        // 内部清除选中：重置状态 + 清除高亮 + 更新标记
        private void ClearSelectionInternal()
        {
            ResetState();
            ClearBuildingHighlight();
            UpdateNativeSelectionMarker();
        }

        // 使用原版 ToolBaseSystem.GetRaycastResult 的结果更新悬停状态。
        private void UpdateHoveredTarget()
        {
            HoveredEntity = Entity.Null;
            HoveredKind = SelectionKind.None;
            HoveredSourceEntity = Entity.Null;

            if (!GetRaycastResult(out Entity hitEntity, out _))
            {
                return;
            }

            if (IsRoad(hitEntity))
            {
                HoveredEntity = hitEntity;
                HoveredKind = SelectionKind.Road;
                HoveredSourceEntity = hitEntity;
                return;
            }

            if (IsBuilding(hitEntity))
            {
                HoveredEntity = hitEntity;
                HoveredKind = SelectionKind.Building;
                HoveredSourceEntity = hitEntity;
            }
        }

        // 验证实体是否属于指定选择类型
        private bool IsValidSelection(Entity entity, SelectionKind kind)
        {
            return kind switch
            {
                SelectionKind.Road => IsRoad(entity),
                SelectionKind.Building => IsBuilding(entity),
                _ => false
            };
        }

        private void SyncBuildingHighlight()
        {
            Entity target =
                IsSelecting &&
                HoveredEntity != Entity.Null &&
                HoveredKind == SelectionKind.Building &&
                EntityManager.Exists(HoveredEntity) &&
                !HasConfirmedHoveredTarget
                    ? HoveredEntity
                    : Entity.Null;

            if (m_HighlightedBuildingEntities.Count == 1 &&
                m_HighlightedBuildingEntities[0] == target)
            {
                return;
            }

            ClearBuildingHighlight();

            if (target == Entity.Null)
            {
                return;
            }

            if (!EntityManager.HasComponent<Highlighted>(target))
            {
                EntityManager.AddComponent<Highlighted>(target);
                MarkEntityUpdated(target);
                m_HighlightedBuildingEntities.Add(target);
            }
        }

        private void ClearBuildingHighlight()
        {
            if (m_HighlightedBuildingEntities.Count == 0)
            {
                return;
            }

            for (int i = 0; i < m_HighlightedBuildingEntities.Count; i++)
            {
                Entity entity = m_HighlightedBuildingEntities[i];
                if (EntityManager.Exists(entity) && EntityManager.HasComponent<Highlighted>(entity))
                {
                    EntityManager.RemoveComponent<Highlighted>(entity);
                    MarkEntityUpdated(entity);
                }
            }

            m_HighlightedBuildingEntities.Clear();
        }

        private void MarkEntityUpdated(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.Exists(entity))
            {
                return;
            }

            if (!EntityManager.HasComponent<Updated>(entity))
            {
                EntityManager.AddComponent<Updated>(entity);
            }
        }

        private bool IsRoad(Entity entity)
        {
            return entity != Entity.Null &&
                   EntityManager.Exists(entity) &&
                   EntityManager.HasComponent<Edge>(entity);
        }

        private bool IsBuilding(Entity entity)
        {
            if (entity == Entity.Null || !EntityManager.Exists(entity))
            {
                return false;
            }

            if (EntityManager.HasComponent<Edge>(entity))
            {
                return false;
            }

            return EntityManager.HasComponent<PrefabRef>(entity) &&
                   (EntityManager.HasComponent<Game.Buildings.Building>(entity) ||
                    EntityManager.HasComponent<Game.Objects.Transform>(entity));
        }

        // 进入选择模式时确保原版交通路线可见（若之前未开启则记录状态以便退出时恢复）
        private void EnsureVanillaTrafficRoutesVisible()
        {
            if (m_TrafficRoutesSystem == null)
            {
                return;
            }

            bool wasVisible = m_TrafficRoutesSystem.routesVisible;
            m_OpenedVanillaTrafficRoutes = !wasVisible;

            if (!wasVisible)
            {
                m_TrafficRoutesSystem.routesVisible = true;
            }
        }

        // 退出选择模式时恢复原版交通路线可见性（仅恢复由本工具自动打开的）
        private void RestoreVanillaTrafficRoutesVisibility()
        {
            if (m_TrafficRoutesSystem == null)
            {
                m_OpenedVanillaTrafficRoutes = false;
                return;
            }

            if (m_OpenedVanillaTrafficRoutes)
            {
                m_TrafficRoutesSystem.routesVisible = false;
            }

            m_OpenedVanillaTrafficRoutes = false;
        }
    }
}
