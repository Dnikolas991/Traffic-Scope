using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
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

        // ───────────────────────────── 原版建筑高亮管线字段 ─────────────────────────────
        // ToolOutputBarrier：ECS 命令缓冲区系统，用于安全地创建/销毁 Temp 实体。
        // 通过它的 CreateCommandBuffer() 获取 ECB，在适当的同步点回放。
        private ToolOutputBarrier m_ToolOutputBarrier;

        // 用于查询由本工具创建的 CreationDefinition 临时实体，在切换悬停或退出时批量销毁。
        // 只用 CreationDefinition 查询（不含 Updated），因为 GenerateObjectsSystem 处理完毕后
        // 会移除 Updated 组件——如果查询包含 Updated，已处理的实体将无法被销毁，造成残留。
        private EntityQuery m_BuildingDefinitionQuery;

        // 上一帧悬停的建筑实体，用于变化检测，避免每帧重建 CreationDefinition。
        private Entity m_LastHoveredBuilding = Entity.Null;
        // ────────────────────────────────────────────────────────────────────────────────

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
            // 获取 ToolOutputBarrier，用于安全地创建和销毁 Temp 实体
            m_ToolOutputBarrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            // 构建用于查找本工具创建的临时定义实体的查询：
            // 只用 CreationDefinition，不包含 Updated。
            // ——因为 GenerateObjectsSystem 处理完毕后会移除 Updated，
            //   如果查询要求 Updated，已处理的实体将无法被 DestroyBuildingDefinitions 清理。
            m_BuildingDefinitionQuery = GetEntityQuery(
                ComponentType.ReadOnly<CreationDefinition>());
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
            // 销毁所有建筑悬停的临时定义实体
            DestroyBuildingDefinitions();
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

            DestroyBuildingDefinitions();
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

            // 确认选中后销毁悬停用的 Temp 定义实体，
            // 选中态的视觉由原版 ToolSystem.selected 接管。
            DestroyBuildingDefinitions();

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

        // 初始化射线检测参数：使用原版 ToolRaycastSystem，同时支持道路网络和建筑/静态物体的检测。
        // 建筑检测对齐原版 DefaultToolSystem 的射线配置，确保能正确命中 BuildingLot 等。
        public override void InitializeRaycast()
        {
            base.InitializeRaycast();

            // 检测地面、高架和地下层
            m_ToolRaycastSystem.collisionMask =
                CollisionMask.OnGround | CollisionMask.Overground;

            // 道路/轨道需要 Net，建筑等静态对象需要 StaticObjects
            m_ToolRaycastSystem.typeMask = TypeMask.Net | TypeMask.StaticObjects;

            // 建筑相关射线标志：对齐原版 DefaultToolSystem 的配置
            //   OutsideConnections - 检测外部连接
            //   Decals             - 检测贴花
            //   BuildingLots       - 检测建筑地块（确保点击建筑地块时能命中建筑）
            // 保留道路相关的 Cargo / Passenger / EditorContainers 标志。
            m_ToolRaycastSystem.raycastFlags =
                RaycastFlags.Cargo |
                RaycastFlags.Passenger |
                RaycastFlags.EditorContainers |
                RaycastFlags.OutsideConnections |
                RaycastFlags.Decals |
                RaycastFlags.BuildingLots;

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

            // 使用原版 CreationDefinition 管线更新建筑悬停高亮
            // （道路悬停仍由 OverlaySystem 负责，此处不改动）
            //
            // 注意：后续 UpdateBuildingHover 会直接操作 EntityManager（主线程），
            // 因此需要先完成 inputDeps，确保没有未完成的 Job 在读取 ECS 数据。
            inputDeps.Complete();
            UpdateBuildingHover();

            // 将当前 ECB 的依赖注册到 ToolOutputBarrier，
            // 确保屏障回放时所有前置作业已完成。
            m_ToolOutputBarrier.AddJobHandleForProducer(inputDeps);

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

        // 内部清除选中：重置状态 + 销毁建筑悬停定义 + 更新标记
        private void ClearSelectionInternal()
        {
            ResetState();
            DestroyBuildingDefinitions();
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

        // ───────────────────────── 原版建筑高亮管线（CreationDefinition + Temp 实体） ─────────────────────────
        //
        // 核心原理：
        //   不再使用自定义 Overlay 或 Highlighted 组件来绘制建筑高亮。
        //   改为模仿原版 DefaultToolSystem 的做法：创建携带 CreationDefinition + ObjectDefinition 的临时实体，
        //   标记 CreationFlags.Select，由下游 GenerateObjectsSystem → ApplyObjectsSystem →
        //   BatchInstanceSystem 自动完成 mesh 级 Outline 描边渲染。
        //
        // 数据流：
        //   SelectionToolSystem (本系统)
        //     → 创建 Temp 实体 { CreationDefinition(m_Original=building, m_Flags=Select),
        //                         ObjectDefinition(transform), Updated }
        //     → GenerateObjectsSystem (查询: CreationDefinition + Updated + (ObjectDefinition|NetCourse))
        //       将 CreationFlags.Select 转换为 TempFlags.Select，创建 Temp 对象
        //     → ApplyObjectsSystem 应用 Temp 对象到场景
        //     → BatchInstanceSystem 检测到 TempFlags.Select，设置 MeshLayer.Outline + SubMeshFlags.OutlineOnly
        //     → 渲染管线自动以 Outline 模式绘制建筑的所有子网格（包括子物体、升级件等）
        //
        // 关键约束：
        //   - ObjectDefinition 是必须的！GenerateObjectsSystem 的查询条件要求存在 ObjectDefinition
        //     或 NetCourse 之一，缺少它会导致实体完全不被处理，高亮消失。
        //   - Updated 用于让 GenerateObjectsSystem 初次发现实体；处理完毕后 Updated 会被移除。
        //   - 因此销毁查询只用 CreationDefinition（不含 Updated），确保已处理/未处理的实体都能被清理。
        //
        // 建筑悬停主逻辑：
        //   - 检测悬停建筑是否变化，变化时销毁旧定义、创建新定义
        //   - 已确认选中时自动清除悬停定义（选中视觉由原版接管）
        //   - 支持 ServiceUpgrade（建筑升级件）：自动向上查找父建筑并标记

        private void UpdateBuildingHover()
        {
            // 判断当前是否有有效的建筑悬停目标
            bool hasBuildingTarget =
                IsSelecting &&
                HoveredEntity != Entity.Null &&
                HoveredKind == SelectionKind.Building &&
                EntityManager.Exists(HoveredEntity) &&
                !HasConfirmedHoveredTarget;

            Entity target = hasBuildingTarget ? HoveredEntity : Entity.Null;

            // 变化检测：目标未变则跳过，避免每帧重建定义实体
            if (target == m_LastHoveredBuilding)
            {
                return;
            }

            // 目标已变化 → 先销毁旧的 Temp 定义实体
            DestroyBuildingDefinitions();

            // 无新目标 → 结束
            if (target == Entity.Null)
            {
                return;
            }

            // 为新目标创建 Temp 定义实体
            CreateBuildingDefinition(target);
            m_LastHoveredBuilding = target;
        }

        // 销毁所有由本工具创建的临时定义实体。
        // 查询只用 CreationDefinition（不含 Updated），因为 GenerateObjectsSystem 处理完毕后
        // 会移除 Updated，如果含 Updated 的查询会遗漏已处理的实体，导致残留。
        // 注意：本工具是当前活跃工具，DefaultToolSystem 不会同时运行，
        // 因此这些查询到的定义实体一定是我们创建的。
        private void DestroyBuildingDefinitions()
        {
            if (!m_BuildingDefinitionQuery.IsEmptyIgnoreFilter)
            {
                EntityManager.DestroyEntity(m_BuildingDefinitionQuery);
            }

            m_LastHoveredBuilding = Entity.Null;
        }

        // 为目标建筑实体创建 Temp 定义实体，触发原版高亮管线。
        //
        // 除 CreationDefinition + Updated 外，还添加 ObjectDefinition：
        //   GenerateObjectsSystem 的查询条件是「CreationDefinition + Updated + (ObjectDefinition 或 NetCourse)」，
        //   没有 ObjectDefinition 实体会被直接跳过，高亮管线不会启动。
        //
        // ObjectDefinition 的数据来源：
        //   - 从建筑的 Game.Objects.Transform 读取世界空间位置和旋转
        //   - Scale 设为 (1,1,1)，LocalPosition/LocalRotation 为零/单位四元数
        //   - ParentMesh/GroupIndex/PrefabSubIndex 设为 -1（表示没有父 Mesh / 不限定索引）
        //   - Probability 设为 100（确保始终被选中）
        //
        // ServiceUpgrade（建筑升级件）特殊处理：
        //   原版建筑升级件（如建筑侧翼、附加组件）通过 Owner 组件链接到父建筑。
        //   如果射线命中的是升级件，需要向上查找到父建筑，并同时标记父建筑和当前实体，
        //   确保整个建筑组合体都能被正确描边。
        private void CreateBuildingDefinition(Entity buildingEntity)
        {
            // 从 ToolOutputBarrier 获取命令缓冲区，实体创建将在屏障回放点执行
            EntityCommandBuffer ecb = m_ToolOutputBarrier.CreateCommandBuffer();

            Entity actualEntity = buildingEntity;

            // ── ServiceUpgrade 处理：命中升级件时向上查找到父建筑 ──
            bool isServiceUpgrade = EntityManager.HasComponent<Game.Buildings.ServiceUpgrade>(buildingEntity)
                                    && EntityManager.HasComponent<Owner>(buildingEntity);

            if (isServiceUpgrade)
            {
                Owner owner = EntityManager.GetComponentData<Owner>(buildingEntity);
                actualEntity = owner.m_Owner;

                // 先为父建筑创建一条定义（含 Select + Parent + Duplicate 标志，以及 ObjectDefinition）
                AddDefinitionEntity(ecb, actualEntity,
                    CreationFlags.Select | CreationFlags.Parent | CreationFlags.Duplicate);
            }

            // ── 为实际目标实体创建定义 ──
            AddDefinitionEntity(ecb, actualEntity, CreationFlags.Select);
        }

        // 向 ECB 添加一条完整的定义实体：CreationDefinition + ObjectDefinition + Updated。
        // targetEntity 是实际建筑实体（已解析 Owner 链之后的结果），用于读取 Transform。
        private void AddDefinitionEntity(EntityCommandBuffer ecb, Entity targetEntity, CreationFlags flags)
        {
            Entity defEntity = ecb.CreateEntity();

            // 核心：CreationDefinition，m_Original 指向原始建筑实体，m_Flags 决定下游行为
            ecb.AddComponent(defEntity, new CreationDefinition
            {
                m_Original = targetEntity,
                m_Flags = flags
            });

            // 必须：ObjectDefinition，满足 GenerateObjectsSystem 的查询条件
            //   GenerateObjectsSystem 查询: CreationDefinition + Updated + Any(ObjectDefinition | NetCourse)
            //   没有 ObjectDefinition 实体不会被扫描，Select 标记永远不会到达渲染管线。
            ObjectDefinition objectDef = default;
            if (EntityManager.HasComponent<Game.Objects.Transform>(targetEntity))
            {
                Game.Objects.Transform transform =
                    EntityManager.GetComponentData<Game.Objects.Transform>(targetEntity);
                objectDef.m_Position = transform.m_Position;
                objectDef.m_Rotation = transform.m_Rotation;
            }
            // 如果实体有 Elevation 组件（地面高度），也读取出来
            if (EntityManager.HasComponent<Game.Objects.Elevation>(targetEntity))
            {
                Game.Objects.Elevation elevation =
                    EntityManager.GetComponentData<Game.Objects.Elevation>(targetEntity);
                objectDef.m_Elevation = elevation.m_Elevation;
            }
            objectDef.m_Scale = new float3(1f, 1f, 1f);
            objectDef.m_LocalPosition = float3.zero;
            objectDef.m_LocalRotation = quaternion.identity;
            objectDef.m_Intensity = 1f;
            objectDef.m_ParentMesh = -1;
            objectDef.m_GroupIndex = -1;
            objectDef.m_Probability = 100;
            objectDef.m_PrefabSubIndex = -1;
            ecb.AddComponent(defEntity, objectDef);

            // Updated：让 GenerateObjectsSystem 在下一帧发现并处理这个新实体
            ecb.AddComponent<Updated>(defEntity);
        }

        // ──────────────────────────────────────────────────────────────────────────────────────────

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
