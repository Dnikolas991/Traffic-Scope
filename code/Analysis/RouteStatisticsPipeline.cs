using System.Collections.Generic;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Transit_Scope.code
{
    // 路线统计管线核心实现：负责目标集构建、路径源匹配、交通分类与 9 类聚合
    internal sealed class RouteStatisticsPipeline
    {
        // 路径源匹配方式枚举
        private enum MatchKind
        {
            None = 0,
            PathElementTarget = 1,   // 路径元素目标命中
            DirectTarget = 2,        // 直接 Target 组件命中
            CurrentLane = 3,         // 当前车道命中
            NavigationLane = 4       // 导航车道命中
        }

        // ECS 实体管理器
        private readonly EntityManager m_EntityManager;
        // 路径源查询：筛选所有包含 PathOwner 或 TrainCurrentLane 且未被删除的实体
        private readonly EntityQuery m_PathSourceQuery;
        private readonly RouteOverlayBuilder m_Overlay = new();
        private readonly EntityQuery m_Config;
        private readonly PrefabSystem m_Prefabs;
        private readonly Game.Rendering.RenderingSystem m_Rendering;
        // 去重集：确保路径源不重复添加
        private readonly HashSet<Entity> m_SourceSet = new();
        // 控制器去重集：防止同一控制器被多次计入
        private readonly HashSet<Entity> m_ControllerDedupe = new();
        // 控制器解析缓存：单次扫描内避免对同一实体重复解析 Controller
        private readonly Dictionary<Entity, Entity> m_ControllerCache = new();

        // 构造函数：从系统获取 EntityManager 并创建路径源查询
        public RouteStatisticsPipeline(GameSystemBase system)
        {
            m_System = system;
            m_EntityManager = system.EntityManager;
            m_Config = m_EntityManager.CreateEntityQuery(ComponentType.ReadOnly<RouteConfigurationData>());
            m_Prefabs = system.World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Rendering = system.World.GetOrCreateSystemManaged<Game.Rendering.RenderingSystem>();
            m_PathSourceQuery = m_EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<UpdateFrame>()  // 必须有更新帧组件，表示活跃实体
                },
                Any = new[]
                {
                    ComponentType.ReadOnly<PathOwner>(),        // 路径所有者
                    ComponentType.ReadOnly<TrainCurrentLane>()  // 火车当前车道
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),   // 排除已删除
                    ComponentType.ReadOnly<Game.Tools.Temp>()  // 排除临时构造实体
                }
            }, new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<HumanCurrentLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(),
                    ComponentType.ReadOnly<Game.Objects.Unspawned>() }
            });
        }

        // 主入口：对选中实体执行完整统计流程并返回快照
        private RouteStatisticsTargetSet m_Targets;
        private RouteStatisticsSelectionContext m_Context;
        private readonly RouteGeometryCache m_Geometry = new();
        private readonly GameSystemBase m_System;
        private readonly List<(Entity Owner, ComponentType Type, uint Version)> m_TargetDependencies = new();

        private bool TryGetVersion(Entity owner, ComponentType type, out uint version)
        {
            version = 0;
            if (!m_EntityManager.Exists(owner) || !m_EntityManager.HasComponent(owner, type)) return false;
            var handle = m_System.GetDynamicComponentTypeHandle(type);
            version = m_EntityManager.GetChunk(owner).GetChangeVersion(ref handle);
            return true;
        }

        private uint Version(Entity owner, ComponentType type)
        {
            TryGetVersion(owner, type, out uint version);
            return version;
        }

        // 记录依赖并返回该组件当前是否存在，供 AddSub* 调用方直接判断，避免再重复做 Exists + HasBuffer。
        private bool Watch(Entity owner, ComponentType type)
        {
            bool present = TryGetVersion(owner, type, out uint version);
            m_TargetDependencies.Add((owner, type, version));
            return present;
        }

        private bool TargetsChanged()
        {
            foreach (var dependency in m_TargetDependencies)
                if (Version(dependency.Owner, dependency.Type) != dependency.Version) return true;
            return false;
        }

        public void Reset()
        {
            m_Context = null;
            m_Targets = null;
            m_TargetDependencies.Clear();
            m_Geometry.Clear();
            m_Overlay.ResetLaneCache();
            m_Overlay.Clear();
        }

        public IEnumerable<int> Scan(RouteStatisticsSelectionContext context, RouteStatisticsSnapshot result)
        {
            if (m_Context == null || m_Context.SelectedEntity != context.SelectedEntity ||
                m_Context.SelectedIndex != context.SelectedIndex || m_Context.SelectedKind != context.SelectedKind)
                Reset();
            m_Context = context;
            if (m_Targets == null || TargetsChanged())
            {
                m_TargetDependencies.Clear();
                m_Targets = BuildTargetSet(context);
            }
            result.TargetSet = m_Targets;
            var matches = new List<Entity>();
            m_ControllerDedupe.Clear();
            m_ControllerCache.Clear();
            Entity[] candidates;
            using (var entities = m_PathSourceQuery.ToEntityArray(Allocator.Temp))
                candidates = entities.ToArray();
            for (int i = 0; i < candidates.Length; i++)
            {
                MatchCandidate(candidates[i], m_Targets, matches);
                if ((i & 15) == 15) yield return 0;
            }
            yield return 1;
            var sources = BuildActiveSourceRecords(context, matches);
            bool draw = !m_Config.IsEmptyIgnoreFilter;
            if (draw) m_Overlay.SetWidths(m_Config.GetSingleton<RouteConfigurationData>(), m_Prefabs);
            var tracks = new Dictionary<Entity, RouteTrack>();
            foreach (var record in sources)
            {
                if (m_EntityManager.Exists(record.SourceEntity) && !m_EntityManager.HasComponent<Deleted>(record.SourceEntity))
                {
                    record.VisualizationKind = ClassifyVisualizationKind(record.SourceEntity);
                    result.MatchedSources.Add(record);
                    var track = draw ? CollectOverlayPath(record) : null;
                    if (track != null) tracks.Add(record.SourceEntity, track);
                }
                yield return 1;
            }
            result.Buckets.AddRange(Aggregate(result.MatchedSources));
            if (!draw) yield break;
            foreach (var stage in m_Geometry.Build(m_EntityManager, m_Overlay, tracks, result))
                yield return stage;
        }

        private RouteStatisticsTargetSet BuildTargetSet(RouteStatisticsSelectionContext context)
        {
            RouteStatisticsTargetSet set = new();
            Entity selectedEntity = context.SelectedEntity;
            if (selectedEntity == Entity.Null || !m_EntityManager.Exists(selectedEntity))
            {
                return set;
            }

            // 加入选中实体本身及其子结构
            Watch(selectedEntity, ComponentType.ReadOnly<Attached>());
            Watch(selectedEntity, ComponentType.ReadOnly<Owner>());
            Watch(selectedEntity, ComponentType.ReadOnly<Game.Objects.OutsideConnection>());
            Watch(selectedEntity, ComponentType.ReadOnly<SpawnLocationElement>());
            Watch(selectedEntity, ComponentType.ReadOnly<Renter>());
            Watch(selectedEntity, ComponentType.ReadOnly<AggregateElement>());
            Watch(selectedEntity, ComponentType.ReadOnly<ConnectedRoute>());
            set.Add(selectedEntity);
            AddSubLanes(selectedEntity, set);
            AddSubNets(selectedEntity, set);
            AddSubAreas(selectedEntity, set);
            AddSubObjects(selectedEntity, set);

            // 如果选中实体有 Attached 父节点，也将父节点及其子结构加入目标集
            if (m_EntityManager.HasComponent<Attached>(selectedEntity))
            {
                Entity parent = m_EntityManager.GetComponentData<Attached>(selectedEntity).m_Parent;
                if (parent != Entity.Null && m_EntityManager.Exists(parent))
                {
                    set.Add(parent);
                    AddSubLanes(parent, set);
                    AddSubNets(parent, set);
                    AddSubAreas(parent, set);
                    AddSubObjects(parent, set);
                }
            }

            // 展开 SpawnLocation 生成点
            if (m_EntityManager.HasBuffer<SpawnLocationElement>(selectedEntity))
            {
                DynamicBuffer<SpawnLocationElement> spawnLocations = m_EntityManager.GetBuffer<SpawnLocationElement>(selectedEntity, true);
                for (int i = 0; i < spawnLocations.Length; i++)
                {
                    set.Add(spawnLocations[i].m_SpawnLocation);
                }
            }

            // 展开租户 Renter
            if (m_EntityManager.HasBuffer<Renter>(selectedEntity))
            {
                DynamicBuffer<Renter> renters = m_EntityManager.GetBuffer<Renter>(selectedEntity, true);
                for (int i = 0; i < renters.Length; i++)
                {
                    set.Add(renters[i].m_Renter);
                }
            }

            // 展开 Aggregate 聚合元素：如果指定了索引则只取该索引对应的子车道，否则全部展开
            if (m_EntityManager.HasBuffer<AggregateElement>(selectedEntity))
            {
                DynamicBuffer<AggregateElement> aggregateElements = m_EntityManager.GetBuffer<AggregateElement>(selectedEntity, true);
                if (context.SelectedIndex.HasValue &&
                    context.SelectedIndex.Value >= 0 &&
                    context.SelectedIndex.Value < aggregateElements.Length)
                {
                    AddSubLanes(aggregateElements[context.SelectedIndex.Value].m_Edge, set);
                }
                else
                {
                    for (int i = 0; i < aggregateElements.Length; i++)
                    {
                        AddSubLanes(aggregateElements[i].m_Edge, set);
                    }
                }
            }

            // 展开 ConnectedRoute 连接路线
            if (m_EntityManager.HasBuffer<ConnectedRoute>(selectedEntity))
            {
                DynamicBuffer<ConnectedRoute> connectedRoutes = m_EntityManager.GetBuffer<ConnectedRoute>(selectedEntity, true);
                for (int i = 0; i < connectedRoutes.Length; i++)
                {
                    set.Add(connectedRoutes[i].m_Waypoint);
                }
            }

            // 外部连接：将 Owner 的子车道加入目标集
            if (m_EntityManager.HasComponent<Game.Objects.OutsideConnection>(selectedEntity) &&
                m_EntityManager.HasComponent<Owner>(selectedEntity))
            {
                AddSubLanes(m_EntityManager.GetComponentData<Owner>(selectedEntity).m_Owner, set);
            }

            return set;
        }

        // 收集所有匹配目标集的路径源实体（按控制器去重）
        private void MatchCandidate(Entity source, RouteStatisticsTargetSet targets, List<Entity> matches)
        {
            if (MatchSourceReason(source, targets) == MatchKind.None) return;
            if (!PassesPublicTransportGate(source)) return;
            var controller = ResolveController(source);
            var key = controller == Entity.Null ? source : controller;
            if (m_ControllerDedupe.Add(key)) matches.Add(key);
        }

        private List<MatchedPathSourceRecord> BuildActiveSourceRecords(RouteStatisticsSelectionContext context, List<Entity> matchedPathSources)
        {
            List<MatchedPathSourceRecord> result = new();
            m_SourceSet.Clear();

            Entity selectedEntity = context.SelectedEntity;

            // 如果选中实体有 CurrentTransport，追踪到实际交通工具实体
            if (m_EntityManager.HasComponent<CurrentTransport>(selectedEntity))
            {
                selectedEntity = m_EntityManager.GetComponentData<CurrentTransport>(selectedEntity).m_CurrentTransport;
            }

            // 解析控制器：有控制器的实体以控制器作为统计入口
            Entity controller = ResolveController(selectedEntity);
            if (controller != Entity.Null)
            {
                selectedEntity = controller;
            }

            // 添加选中实体自身
            AddSourceRecord(selectedEntity, result);

            // 追补当前载具：如果选中实体有 CurrentVehicle，将载具及其控制器也加入
            if (m_EntityManager.HasComponent<CurrentVehicle>(selectedEntity))
            {
                Entity currentVehicle = m_EntityManager.GetComponentData<CurrentVehicle>(selectedEntity).m_Vehicle;
                Entity vehicleController = ResolveController(currentVehicle);
                AddSourceRecord(vehicleController != Entity.Null ? vehicleController : currentVehicle, result);
            }

            // 追补公交乘客：如果实体有 LayoutElement，说明是多车厢公交，收集所有车厢的乘客
            if (m_EntityManager.HasBuffer<LayoutElement>(selectedEntity) &&
                m_EntityManager.GetBuffer<LayoutElement>(selectedEntity, true).Length > 0)
            {
                DynamicBuffer<LayoutElement> layouts = m_EntityManager.GetBuffer<LayoutElement>(selectedEntity, true);
                for (int i = 0; i < layouts.Length; i++)
                {
                    Entity vehicle = layouts[i].m_Vehicle;
                    if (!m_EntityManager.Exists(vehicle) || !m_EntityManager.HasBuffer<Passenger>(vehicle))
                    {
                        continue;
                    }

                    DynamicBuffer<Passenger> passengers = m_EntityManager.GetBuffer<Passenger>(vehicle);
                    for (int j = 0; j < passengers.Length; j++)
                    {
                        AddSourceRecord(passengers[j].m_Passenger, result);
                    }
                }
            }
            else if (m_EntityManager.HasBuffer<Passenger>(selectedEntity))
            {
                // 普通载具：直接收集所有乘客
                DynamicBuffer<Passenger> passengers = m_EntityManager.GetBuffer<Passenger>(selectedEntity, true);
                for (int i = 0; i < passengers.Length; i++)
                {
                    AddSourceRecord(passengers[i].m_Passenger, result);
                }
            }

            // 追补家庭成员：收集所有 HouseholdCitizen 及其载具
            if (m_EntityManager.HasBuffer<HouseholdCitizen>(selectedEntity))
            {
                DynamicBuffer<HouseholdCitizen> householdCitizens = m_EntityManager.GetBuffer<HouseholdCitizen>(selectedEntity, true);
                for (int i = 0; i < householdCitizens.Length; i++)
                {
                    Entity citizen = householdCitizens[i].m_Citizen;
                    if (m_EntityManager.HasComponent<CurrentTransport>(citizen))
                    {
                        citizen = m_EntityManager.GetComponentData<CurrentTransport>(citizen).m_CurrentTransport;
                    }

                    AddSourceRecord(citizen, result);

                    if (m_EntityManager.HasComponent<CurrentVehicle>(citizen))
                    {
                        Entity vehicle = m_EntityManager.GetComponentData<CurrentVehicle>(citizen).m_Vehicle;
                        Entity vehicleController = ResolveController(vehicle);
                        AddSourceRecord(vehicleController != Entity.Null ? vehicleController : vehicle, result);
                    }
                }
            }

            // 加入所有匹配的路径源
            for (int i = 0; i < matchedPathSources.Count; i++)
            {
                AddSourceRecord(matchedPathSources[i], result);
            }

            return result;
        }

        // 将单个源实体转换为 MatchedPathSourceRecord（含去重、路径信息提取、分类）
        private void AddSourceRecord(Entity sourceEntity, List<MatchedPathSourceRecord> result)
        {
            // 空实体、不存在、无 PathElement 或已去重则跳过
            if (sourceEntity == Entity.Null ||
                !m_EntityManager.Exists(sourceEntity) ||
                (!m_EntityManager.HasBuffer<PathElement>(sourceEntity) &&
                 !m_EntityManager.HasComponent<HumanCurrentLane>(sourceEntity)) ||
                !m_SourceSet.Add(sourceEntity))
            {
                return;
            }

            // 获取路径信息
            var record = new MatchedPathSourceRecord { SourceEntity = sourceEntity };
            result.Add(record);
        }

        // 聚合：将匹配源按可视化类型分组，再按路线键值合并，最终输出 9 个有序桶
        private List<RouteStatisticsBucket> Aggregate(List<MatchedPathSourceRecord> matchedSources)
        {
            var buckets = new List<RouteStatisticsBucket>();
            foreach (var kind in RouteVisualizationKinds.Ordered)
                buckets.Add(new RouteStatisticsBucket { Kind = kind, Color = OverlayColors.RouteHex(kind) });
            foreach (var source in matchedSources) buckets[(int)source.VisualizationKind].SourceCount++;
            return buckets;
        }

        private MatchKind MatchSourceReason(Entity source, RouteStatisticsTargetSet targetSet)
        {
            if (!m_EntityManager.Exists(source))
            {
                return MatchKind.None;
            }

            // 方式 1：PathOwner 持有 PathElement，检测 path element 的 target 是否在目标集中
            foreach (var pathElement in RemainingPath(source))
            {
                if ((pathElement.m_Flags & PathElementFlags.Action) == 0 && targetSet.Targets.Contains(pathElement.m_Target))
                    return MatchKind.PathElementTarget;
            }

            // 方式 2：直接 Target 组件命中
            if (m_EntityManager.HasComponent<Target>(source) &&
                targetSet.Targets.Contains(m_EntityManager.GetComponentData<Target>(source).m_Target))
            {
                return MatchKind.DirectTarget;
            }

            // 方式 3：人类当前车道命中
            if (m_EntityManager.HasComponent<HumanCurrentLane>(source) &&
                targetSet.Targets.Contains(m_EntityManager.GetComponentData<HumanCurrentLane>(source).m_Lane))
            {
                return MatchKind.CurrentLane;
            }

            // 方式 4：汽车车类（Car + CurrentLane / NavigationLane）
            if (m_EntityManager.HasComponent<CarCurrentLane>(source))
            {
                if (targetSet.Targets.Contains(m_EntityManager.GetComponentData<CarCurrentLane>(source).m_Lane))
                {
                    return MatchKind.CurrentLane;
                }

                if (m_EntityManager.HasBuffer<CarNavigationLane>(source))
                {
                    DynamicBuffer<CarNavigationLane> navigationLanes = m_EntityManager.GetBuffer<CarNavigationLane>(source);
                    for (int i = 0; i < navigationLanes.Length; i++)
                    {
                        if (targetSet.Targets.Contains(navigationLanes[i].m_Lane))
                        {
                            return MatchKind.NavigationLane;
                        }
                    }
                }
            }

            // 方式 5：船只车类
            if (m_EntityManager.HasComponent<WatercraftCurrentLane>(source))
            {
                if (targetSet.Targets.Contains(m_EntityManager.GetComponentData<WatercraftCurrentLane>(source).m_Lane))
                {
                    return MatchKind.CurrentLane;
                }

                if (m_EntityManager.HasBuffer<WatercraftNavigationLane>(source))
                {
                    DynamicBuffer<WatercraftNavigationLane> navigationLanes = m_EntityManager.GetBuffer<WatercraftNavigationLane>(source);
                    for (int i = 0; i < navigationLanes.Length; i++)
                    {
                        if (targetSet.Targets.Contains(navigationLanes[i].m_Lane))
                        {
                            return MatchKind.NavigationLane;
                        }
                    }
                }
            }

            // 方式 6：飞机车类
            if (m_EntityManager.HasComponent<AircraftCurrentLane>(source))
            {
                if (targetSet.Targets.Contains(m_EntityManager.GetComponentData<AircraftCurrentLane>(source).m_Lane))
                {
                    return MatchKind.CurrentLane;
                }

                if (m_EntityManager.HasBuffer<AircraftNavigationLane>(source))
                {
                    DynamicBuffer<AircraftNavigationLane> navigationLanes = m_EntityManager.GetBuffer<AircraftNavigationLane>(source);
                    for (int i = 0; i < navigationLanes.Length; i++)
                    {
                        if (targetSet.Targets.Contains(navigationLanes[i].m_Lane))
                        {
                            return MatchKind.NavigationLane;
                        }
                    }
                }
            }

            // 方式 7：火车车类（有前后两个车道）
            if (m_EntityManager.HasComponent<TrainCurrentLane>(source))
            {
                TrainCurrentLane currentLane = m_EntityManager.GetComponentData<TrainCurrentLane>(source);
                if (targetSet.Targets.Contains(currentLane.m_Front.m_Lane) ||
                    targetSet.Targets.Contains(currentLane.m_Rear.m_Lane))
                {
                    return MatchKind.CurrentLane;
                }

                if (m_EntityManager.HasBuffer<TrainNavigationLane>(source))
                {
                    DynamicBuffer<TrainNavigationLane> navigationLanes = m_EntityManager.GetBuffer<TrainNavigationLane>(source);
                    for (int i = 0; i < navigationLanes.Length; i++)
                    {
                        if (targetSet.Targets.Contains(navigationLanes[i].m_Lane))
                        {
                            return MatchKind.NavigationLane;
                        }
                    }
                }
            }

            return MatchKind.None;
        }

        // 公共交通闸门判断：有 CurrentVehicle 但无 TransformFrame 的源（纯逻辑实体）需要公共交通验证；
        // 返回 false 表示未通过闸门，无闸门条件时直接通过。CurrentVehicle 组件只读取一次。
        private bool PassesPublicTransportGate(Entity source)
        {
            if (!m_EntityManager.HasComponent<CurrentVehicle>(source) ||
                m_EntityManager.HasBuffer<TransformFrame>(source))
            {
                return true;
            }

            Entity vehicle = m_EntityManager.GetComponentData<CurrentVehicle>(source).m_Vehicle;
            return m_EntityManager.Exists(vehicle) &&
                   m_EntityManager.HasComponent<Game.Vehicles.PublicTransport>(vehicle);
        }

        // 递归展开子对象及其子结构
        private void AddSubObjects(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!Watch(entity, ComponentType.ReadOnly<Game.Objects.SubObject>())) return;

            DynamicBuffer<Game.Objects.SubObject> subObjects = m_EntityManager.GetBuffer<Game.Objects.SubObject>(entity, true);
            for (int i = 0; i < subObjects.Length; i++)
            {
                Entity subObject = subObjects[i].m_SubObject;
                targetSet.Add(subObject);
                AddSubLanes(subObject, targetSet);
                AddSubNets(subObject, targetSet);
                AddSubAreas(subObject, targetSet);
                AddSubObjects(subObject, targetSet);  // 递归展开嵌套子对象
            }
        }

        // 展开子网络：将子网络的子车道加入目标集
        private void AddSubNets(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!Watch(entity, ComponentType.ReadOnly<Game.Net.SubNet>())) return;

            DynamicBuffer<Game.Net.SubNet> subNets = m_EntityManager.GetBuffer<Game.Net.SubNet>(entity, true);
            for (int i = 0; i < subNets.Length; i++)
            {
                AddSubLanes(subNets[i].m_SubNet, targetSet);
            }
        }

        // 展开子区域及其嵌套子结构
        private void AddSubAreas(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!Watch(entity, ComponentType.ReadOnly<Game.Areas.SubArea>())) return;

            DynamicBuffer<Game.Areas.SubArea> subAreas = m_EntityManager.GetBuffer<Game.Areas.SubArea>(entity, true);
            for (int i = 0; i < subAreas.Length; i++)
            {
                Entity area = subAreas[i].m_Area;
                targetSet.Add(area);
                AddSubLanes(area, targetSet);
                AddSubAreas(area, targetSet);  // 递归展开嵌套区域
            }
        }

        // 展开子车道：只加入具有有效 PathMethods 的子车道
        private void AddSubLanes(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!Watch(entity, ComponentType.ReadOnly<Game.Net.SubLane>())) return;

            DynamicBuffer<Game.Net.SubLane> subLanes = m_EntityManager.GetBuffer<Game.Net.SubLane>(entity, true);
            for (int i = 0; i < subLanes.Length; i++)
            {
                if (subLanes[i].m_PathMethods != 0 ||
                    m_EntityManager.HasComponent<Game.Net.PedestrianLane>(subLanes[i].m_SubLane) ||
                    m_EntityManager.HasComponent<Game.Net.AreaLane>(subLanes[i].m_SubLane))
                {
                    targetSet.Add(subLanes[i].m_SubLane);
                }
            }
        }

        // 构建剩余道路边列表：从起始索引开始提取非重复的道路边（跳过当前边）
        private IEnumerable<PathElement> RemainingPath(Entity source)
        {
            PathElement last = default;
            Entity owner = source;
            for (int pass = 0; pass < 2; pass++)
            {
                if (m_EntityManager.HasBuffer<PathElement>(owner))
                {
                    var path = m_EntityManager.GetBuffer<PathElement>(owner, true);
                    int start = m_EntityManager.HasComponent<PathOwner>(owner)
                        ? math.clamp(m_EntityManager.GetComponentData<PathOwner>(owner).m_ElementIndex, 0, path.Length) : 0;
                    if (pass == 1 && last.m_Target != Entity.Null)
                    {
                        for (int i = start; i < path.Length; i++)
                            if (path[i].m_Target == last.m_Target && path[i].m_TargetDelta.Equals(last.m_TargetDelta))
                            {
                                start = i + 1;
                                break;
                            }
                    }
                    for (int i = start; i < path.Length; i++)
                    {
                        last = path[i];
                        yield return last;
                    }
                }
                if (pass != 0 || !m_EntityManager.HasComponent<HumanCurrentLane>(source) ||
                    !m_EntityManager.HasComponent<Game.Creatures.GroupMember>(source)) yield break;
                owner = m_EntityManager.GetComponentData<Game.Creatures.GroupMember>(source).m_Leader;
                if (owner == source || !m_EntityManager.Exists(owner)) yield break;
            }
        }

        private RouteTrack CollectOverlayPath(MatchedPathSourceRecord record)
        {
            Entity source = record.SourceEntity;
            if (m_EntityManager.HasComponent<CurrentVehicle>(source) &&
                m_EntityManager.Exists(m_EntityManager.GetComponentData<CurrentVehicle>(source).m_Vehicle))
                return null;
            Entity mover = source;
            if (m_EntityManager.HasBuffer<LayoutElement>(source))
            {
                var layout = m_EntityManager.GetBuffer<LayoutElement>(source, true);
                if (layout.Length > 0) mover = layout[0].m_Vehicle;
            }
            if (!m_EntityManager.Exists(mover)) return null;
            RouteTrack track = new(mover, record.VisualizationKind) { Source = source };
            if (record.VisualizationKind == RouteVisualizationKind.Human &&
                m_EntityManager.HasComponent<HumanNavigation>(mover) &&
                m_EntityManager.HasComponent<HumanCurrentLane>(mover) &&
                !m_EntityManager.HasComponent<Game.Objects.Unspawned>(mover))
                track.HasWalkingHead = true;
            bool endOfLeg = false;
            void Add(Entity lane, float2 range)
            {
                if (endOfLeg || lane == Entity.Null) return;
                if (m_EntityManager.HasComponent<Game.Net.ParkingLane>(lane) ||
                    m_EntityManager.HasComponent<Game.Routes.Position>(lane) ||
                    m_EntityManager.HasComponent<Game.Routes.TransportStop>(lane) ||
                    (m_EntityManager.HasComponent<Game.Net.ConnectionLane>(lane) &&
                     (m_EntityManager.GetComponentData<Game.Net.ConnectionLane>(lane).m_Flags & ConnectionLaneFlags.Parking) != 0))
                {
                    endOfLeg = true;
                    return;
                }
                if (range.x == range.y || !math.all(math.isfinite(range))) return;
                int last = track.Steps.Count - 1;
                if (last >= 0)
                {
                    var previous = track.Steps[last];
                    float sign = math.sign(range.y - range.x);
                    if (previous.Lane == lane && sign == math.sign(previous.Range.y - previous.Range.x) &&
                        sign * range.x <= sign * previous.Range.y && sign * range.y >= sign * previous.Range.x)
                    {
                        track.Steps[last] = (lane, new float2(previous.Range.x, sign * math.max(sign * previous.Range.y, sign * range.y)));
                        return;
                    }
                }
                track.Steps.Add((lane, math.saturate(range)));
            }

            if (m_EntityManager.HasComponent<CarCurrentLane>(mover))
            {
                var current = m_EntityManager.GetComponentData<CarCurrentLane>(mover);
                Add(current.m_Lane, current.m_CurvePosition.xz);
            }
            else if (m_EntityManager.HasComponent<HumanCurrentLane>(mover))
            {
                var current = m_EntityManager.GetComponentData<HumanCurrentLane>(mover);
                Add(current.m_Lane, current.m_CurvePosition);
            }
            else if (m_EntityManager.HasComponent<TrainCurrentLane>(mover))
            {
                var current = m_EntityManager.GetComponentData<TrainCurrentLane>(mover).m_Front;
                Add(current.m_Lane, current.m_CurvePosition.yw);
            }
            else if (m_EntityManager.HasComponent<WatercraftCurrentLane>(mover))
            {
                var current = m_EntityManager.GetComponentData<WatercraftCurrentLane>(mover);
                Add(current.m_Lane, current.m_CurvePosition.xz);
            }
            else if (m_EntityManager.HasComponent<AircraftCurrentLane>(mover))
            {
                var current = m_EntityManager.GetComponentData<AircraftCurrentLane>(mover);
                Add(current.m_Lane, current.m_CurvePosition.xz);
            }
            if (track.Steps.Count > 0 && m_EntityManager.HasComponent<Game.Objects.Transform>(mover))
            {
                var head = track.Steps[0];
                if (m_EntityManager.HasComponent<Curve>(head.Lane))
                {
                    var curve = m_EntityManager.GetComponentData<Curve>(head.Lane).m_Bezier;
                    Colossal.Mathematics.MathUtils.Distance(curve, track.RenderPosition(m_EntityManager, m_Rendering), out float t);
                    head.Range.x = head.Range.x < head.Range.y ? math.min(t, head.Range.x) : math.max(t, head.Range.x);
                    track.Steps[0] = head;
                }
            }
            if (m_EntityManager.HasBuffer<CarNavigationLane>(source))
            {
                var nav = m_EntityManager.GetBuffer<CarNavigationLane>(source, true);
                for (int i = 0; i < nav.Length; i++) Add(nav[i].m_Lane, nav[i].m_CurvePosition);
            }
            if (m_EntityManager.HasBuffer<TrainNavigationLane>(source))
            {
                var nav = m_EntityManager.GetBuffer<TrainNavigationLane>(source, true);
                for (int i = 0; i < nav.Length; i++) Add(nav[i].m_Lane, nav[i].m_CurvePosition);
            }
            if (m_EntityManager.HasBuffer<WatercraftNavigationLane>(source))
            {
                var nav = m_EntityManager.GetBuffer<WatercraftNavigationLane>(source, true);
                for (int i = 0; i < nav.Length; i++) Add(nav[i].m_Lane, nav[i].m_CurvePosition);
            }
            if (m_EntityManager.HasBuffer<AircraftNavigationLane>(source))
            {
                var nav = m_EntityManager.GetBuffer<AircraftNavigationLane>(source, true);
                for (int i = 0; i < nav.Length; i++) Add(nav[i].m_Lane, nav[i].m_CurvePosition);
            }
            bool walking = record.VisualizationKind == RouteVisualizationKind.Human;
            foreach (var step in RemainingPath(source))
            {
                if (endOfLeg) break;
                Entity target = step.m_Target;
                if (!m_EntityManager.Exists(target)) continue;
                bool secondary = (step.m_Flags & PathElementFlags.Secondary) != 0;
                var flags = m_EntityManager.HasComponent<Game.Net.ConnectionLane>(target)
                    ? m_EntityManager.GetComponentData<Game.Net.ConnectionLane>(target).m_Flags : 0;
                if (walking ? secondary || m_EntityManager.HasComponent<Game.Net.CarLane>(target) ||
                        (flags & (ConnectionLaneFlags.Road | ConnectionLaneFlags.Parking)) != 0
                    : (!secondary && m_EntityManager.HasComponent<Game.Net.PedestrianLane>(target)) ||
                        (flags & (ConnectionLaneFlags.Parking | (secondary ? 0 : ConnectionLaneFlags.Pedestrian))) != 0)
                    break;
                if ((step.m_Flags & PathElementFlags.Action) != 0)
                {
                    if (!walking || m_EntityManager.HasComponent<Game.Routes.TransportStop>(target) ||
                        m_EntityManager.HasComponent<Game.Routes.Position>(target) ||
                        m_EntityManager.HasComponent<Game.Net.ParkingLane>(target)) break;
                    continue;
                }
                Add(target, step.m_TargetDelta);
            }
            return track;
        }

        // 解析实体的控制器：有 Controller 组件时返回其控制器实体。
        // 结果按实体缓存在单次扫描内，避免 MatchCandidate / 源记录构建 / 分类阶段对同一实体重复解析。
        private Entity ResolveController(Entity source)
        {
            if (source == Entity.Null) return Entity.Null;
            if (m_ControllerCache.TryGetValue(source, out Entity cached)) return cached;

            Entity result = Entity.Null;
            if (m_EntityManager.Exists(source) && m_EntityManager.HasComponent<Controller>(source))
            {
                Entity controller = m_EntityManager.GetComponentData<Controller>(source).m_Controller;
                if (controller != Entity.Null && m_EntityManager.Exists(controller)) result = controller;
            }

            m_ControllerCache[source] = result;
            return result;
        }

        private RouteVisualizationKind ClassifyVisualizationKind(Entity sourceEntity)
        {
            if (m_EntityManager.HasComponent<HumanCurrentLane>(sourceEntity))
                return RouteVisualizationKind.Human;

            // 候选实体（源/控制器/当前载具/载具控制器）只计算一次，供后续所有分类判断复用，避免重复分配与重复解析控制器。
            List<Entity> candidates = GetClassificationCandidates(sourceEntity);

            // 人类
            if (HasAnyClassificationComponent<Human>(candidates))
            {
                return RouteVisualizationKind.Human;
            }

            // 船只
            if (HasAnyClassificationComponent<Watercraft>(candidates))
            {
                return RouteVisualizationKind.Watercraft;
            }

            // 飞机
            if (HasAnyClassificationComponent<Aircraft>(candidates))
            {
                return RouteVisualizationKind.Aircraft;
            }

            // 火车
            if (HasAnyClassificationComponent<Train>(candidates))
            {
                return RouteVisualizationKind.Train;
            }

            // 自行车
            if (HasAnyClassificationComponent<Bicycle>(candidates))
            {
                return RouteVisualizationKind.Bicycle;
            }

            // 车类细分：公共服务 → 公共交通 → 货运 → 私家车（依次判断，匹配即停）
            return ClassifyCarLikeEntity(candidates);
        }

        // 车类细分：按"具体功能组件优先，普通 Car 兜底"的顺序判断
        private RouteVisualizationKind ClassifyCarLikeEntity(List<Entity> candidates)
        {
            // 公共服务车辆：救护车、消防车、垃圾车、灵车、维护车、警车、邮政车、囚车、道路维护、工程车
            if (HasAnyComponentOnClassificationEntities<Game.Vehicles.Ambulance, Game.Vehicles.FireEngine, Game.Vehicles.GarbageTruck, Game.Vehicles.Hearse, Game.Vehicles.MaintenanceVehicle, Game.Vehicles.ParkMaintenanceVehicle, Game.Vehicles.PoliceCar, Game.Vehicles.PostVan, Game.Vehicles.PrisonerTransport, Game.Vehicles.RoadMaintenanceVehicle, Game.Vehicles.WorkVehicle>(candidates))
            {
                return RouteVisualizationKind.PublicService;
            }

            // 公共交通：公交车、客运、出租车
            if (HasAnyComponentOnClassificationEntities<Game.Vehicles.PublicTransport, PassengerTransport, Game.Vehicles.Taxi>(candidates))
            {
                return RouteVisualizationKind.PublicTransport;
            }

            // 货运车辆：货运、配送卡车、货物配送车
            if (HasAnyComponentOnClassificationEntities<Game.Vehicles.CargoTransport, Game.Vehicles.DeliveryTruck, GoodsDeliveryVehicle>(candidates))
            {
                return RouteVisualizationKind.CargoFreight;
            }

            // 私家车：有 PersonalCar 组件或普通 Car 组件
            if (HasAnyClassificationComponent<Game.Vehicles.PersonalCar>(candidates) ||
                HasAnyClassificationComponent<Car>(candidates))
            {
                return RouteVisualizationKind.PrivateCar;
            }

            // 对没有明确车辆标签但落入车类路径的实体，安全回退到私家车
            return RouteVisualizationKind.PrivateCar;
        }

        // 检查候选实体列表中是否存在指定组件（泛型单组件版本）
        private bool HasAnyClassificationComponent<T>(List<Entity> candidates)
            where T : unmanaged, IComponentData
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (m_EntityManager.HasComponent<T>(candidates[i]))
                {
                    return true;
                }
            }

            return false;
        }

        // 检查候选实体列表中是否存在指定组件（泛型三组件版本）
        private bool HasAnyComponentOnClassificationEntities<T1, T2, T3>(List<Entity> candidates)
            where T1 : unmanaged, IComponentData
            where T2 : unmanaged, IComponentData
            where T3 : unmanaged, IComponentData
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                Entity candidate = candidates[i];
                if (m_EntityManager.HasComponent<T1>(candidate) ||
                    m_EntityManager.HasComponent<T2>(candidate) ||
                    m_EntityManager.HasComponent<T3>(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        // 检查候选实体列表中是否存在指定组件（泛型十一组件版本，用于公共服务车辆分类）
        private bool HasAnyComponentOnClassificationEntities<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11>(List<Entity> candidates)
            where T1 : unmanaged, IComponentData
            where T2 : unmanaged, IComponentData
            where T3 : unmanaged, IComponentData
            where T4 : unmanaged, IComponentData
            where T5 : unmanaged, IComponentData
            where T6 : unmanaged, IComponentData
            where T7 : unmanaged, IComponentData
            where T8 : unmanaged, IComponentData
            where T9 : unmanaged, IComponentData
            where T10 : unmanaged, IComponentData
            where T11 : unmanaged, IComponentData
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                Entity candidate = candidates[i];
                if (m_EntityManager.HasComponent<T1>(candidate) ||
                    m_EntityManager.HasComponent<T2>(candidate) ||
                    m_EntityManager.HasComponent<T3>(candidate) ||
                    m_EntityManager.HasComponent<T4>(candidate) ||
                    m_EntityManager.HasComponent<T5>(candidate) ||
                    m_EntityManager.HasComponent<T6>(candidate) ||
                    m_EntityManager.HasComponent<T7>(candidate) ||
                    m_EntityManager.HasComponent<T8>(candidate) ||
                    m_EntityManager.HasComponent<T9>(candidate) ||
                    m_EntityManager.HasComponent<T10>(candidate) ||
                    m_EntityManager.HasComponent<T11>(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        // 获取分类候选实体列表：包含源实体自身、控制器、当前载具及载具控制器，避免单一实体导致分类误判
        private List<Entity> GetClassificationCandidates(Entity sourceEntity)
        {
            List<Entity> candidates = new(3);
            AddClassificationCandidate(sourceEntity, candidates);

            Entity controller = ResolveController(sourceEntity);
            AddClassificationCandidate(controller, candidates);

            if (sourceEntity != Entity.Null &&
                m_EntityManager.Exists(sourceEntity) &&
                m_EntityManager.HasComponent<CurrentVehicle>(sourceEntity))
            {
                Entity currentVehicle = m_EntityManager.GetComponentData<CurrentVehicle>(sourceEntity).m_Vehicle;
                AddClassificationCandidate(currentVehicle, candidates);
                AddClassificationCandidate(ResolveController(currentVehicle), candidates);
            }

            return candidates;
        }

        // 将候选实体加入列表（去重）
        private void AddClassificationCandidate(Entity candidate, List<Entity> candidates)
        {
            if (candidate == Entity.Null || !m_EntityManager.Exists(candidate))
            {
                return;
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i] == candidate)
                {
                    return;  // 已存在则跳过
                }
            }

            candidates.Add(candidate);
        }

    }
}
