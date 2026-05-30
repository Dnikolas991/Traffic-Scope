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
        // 工作缓冲区：临时存放路径边
        private readonly List<Entity> m_WorkingEdges = new();
        // 去重集：确保路径源不重复添加
        private readonly HashSet<Entity> m_SourceSet = new();
        // 控制器去重集：防止同一控制器被多次计入
        private readonly HashSet<Entity> m_ControllerDedupe = new();

        // 构造函数：从系统获取 EntityManager 并创建路径源查询
        public RouteStatisticsPipeline(GameSystemBase system)
        {
            m_EntityManager = system.EntityManager;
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
            });
        }

        // 主入口：对选中实体执行完整统计流程并返回快照
        public RouteStatisticsSnapshot Build(Entity selectedEntity, SelectionToolSystem.SelectionKind selectedKind, int? selectedIndex = null)
        {
            // 构建选择上下文
            RouteStatisticsSelectionContext context = new()
            {
                SelectedEntity = selectedEntity,
                SelectedKind = selectedKind,
                SelectedIndex = selectedIndex
            };

            // 步骤 1: 构建目标集（选中实体 + 子对象展开）
            RouteStatisticsTargetSet targetSet = BuildTargetSet(context);
            // 步骤 2: 从所有路径源中筛选命中目标的源
            List<Entity> matchedPathSources = CollectMatchedPathSources(targetSet);
            // 步骤 3: 构建活跃源记录（包含追补的关联源）
            List<MatchedPathSourceRecord> activeSources = BuildActiveSourceRecords(context, matchedPathSources);
            // 步骤 4: 按 9 类可视化类型聚合
            List<RouteStatisticsBucket> buckets = Aggregate(activeSources);

            // 组装快照
            RouteStatisticsSnapshot snapshot = new()
            {
                Context = context,
                TargetSet = targetSet
            };

            snapshot.MatchedSources.AddRange(activeSources);
            snapshot.Buckets.AddRange(buckets);

            Logger.Info(
                $"[RouteStats] Pipeline selected={selectedKind}#{selectedEntity.Index} " +
                $"targetCount={targetSet.Count} matchedSources={activeSources.Count} buckets={buckets.Count}");

            return snapshot;
        }

        // 构建目标集：从选中实体出发，递归展开子实体、子网络、子区域、子对象
        private RouteStatisticsTargetSet BuildTargetSet(RouteStatisticsSelectionContext context)
        {
            RouteStatisticsTargetSet set = new();
            Entity selectedEntity = context.SelectedEntity;
            if (selectedEntity == Entity.Null || !m_EntityManager.Exists(selectedEntity))
            {
                return set;
            }

            // 加入选中实体本身及其子结构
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
                DynamicBuffer<SpawnLocationElement> spawnLocations = m_EntityManager.GetBuffer<SpawnLocationElement>(selectedEntity);
                for (int i = 0; i < spawnLocations.Length; i++)
                {
                    set.Add(spawnLocations[i].m_SpawnLocation);
                }
            }

            // 展开租户 Renter
            if (m_EntityManager.HasBuffer<Renter>(selectedEntity))
            {
                DynamicBuffer<Renter> renters = m_EntityManager.GetBuffer<Renter>(selectedEntity);
                for (int i = 0; i < renters.Length; i++)
                {
                    set.Add(renters[i].m_Renter);
                }
            }

            // 展开 Aggregate 聚合元素：如果指定了索引则只取该索引对应的子车道，否则全部展开
            if (m_EntityManager.HasBuffer<AggregateElement>(selectedEntity))
            {
                DynamicBuffer<AggregateElement> aggregateElements = m_EntityManager.GetBuffer<AggregateElement>(selectedEntity);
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
                DynamicBuffer<ConnectedRoute> connectedRoutes = m_EntityManager.GetBuffer<ConnectedRoute>(selectedEntity);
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
        private List<Entity> CollectMatchedPathSources(RouteStatisticsTargetSet targetSet)
        {
            List<Entity> result = new();
            m_ControllerDedupe.Clear();

            // 遍历所有路径源实体
            using NativeArray<Entity> entities = m_PathSourceQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                Entity source = entities[i];
                MatchKind reason = MatchSourceReason(source, targetSet);
                if (reason == MatchKind.None)
                {
                    continue;
                }

                // 公共交通闸门：需要 CurrentVehicle 具有 PublicTransport 组件才通过
                if (NeedsPublicTransportGate(source) &&
                    (!m_EntityManager.HasComponent<CurrentVehicle>(source) ||
                     !m_EntityManager.Exists(m_EntityManager.GetComponentData<CurrentVehicle>(source).m_Vehicle) ||
                     !m_EntityManager.HasComponent<Game.Vehicles.PublicTransport>(m_EntityManager.GetComponentData<CurrentVehicle>(source).m_Vehicle)))
                {
                    continue;
                }

                // 按控制器去重：有控制器的实体用控制器代替
                Entity controller = ResolveController(source);
                if (controller != Entity.Null)
                {
                    if (m_ControllerDedupe.Add(controller))
                    {
                        result.Add(controller);
                    }

                    continue;
                }

                // 无控制器则直接按源实体去重
                if (m_ControllerDedupe.Add(source))
                {
                    result.Add(source);
                }
            }

            return result;
        }

        // 构建活跃源记录列表：包含选中实体自身、载具、乘客、家庭成员及匹配的路径源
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
                m_EntityManager.GetBuffer<LayoutElement>(selectedEntity).Length > 0)
            {
                DynamicBuffer<LayoutElement> layouts = m_EntityManager.GetBuffer<LayoutElement>(selectedEntity);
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
                DynamicBuffer<Passenger> passengers = m_EntityManager.GetBuffer<Passenger>(selectedEntity);
                for (int i = 0; i < passengers.Length; i++)
                {
                    AddSourceRecord(passengers[i].m_Passenger, result);
                }
            }

            // 追补家庭成员：收集所有 HouseholdCitizen 及其载具
            if (m_EntityManager.HasBuffer<HouseholdCitizen>(selectedEntity))
            {
                DynamicBuffer<HouseholdCitizen> householdCitizens = m_EntityManager.GetBuffer<HouseholdCitizen>(selectedEntity);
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
                !m_EntityManager.HasBuffer<PathElement>(sourceEntity) ||
                !m_SourceSet.Add(sourceEntity))
            {
                return;
            }

            // 获取路径信息
            PathInformation info = m_EntityManager.HasComponent<PathInformation>(sourceEntity)
                ? m_EntityManager.GetComponentData<PathInformation>(sourceEntity)
                : default;

            // 计算路径起始索引（PathOwner 从当前元素位置算起）
            int startIndex = 0;
            if (m_EntityManager.HasComponent<PathOwner>(sourceEntity))
            {
                DynamicBuffer<PathElement> elements = m_EntityManager.GetBuffer<PathElement>(sourceEntity);
                startIndex = math.clamp(m_EntityManager.GetComponentData<PathOwner>(sourceEntity).m_ElementIndex, 0, elements.Length);
            }

            // 构建剩余道路边列表
            TryBuildRemainingEdges(sourceEntity, startIndex, m_WorkingEdges);

            // 组装记录
            MatchedPathSourceRecord record = new()
            {
                SourceEntity = sourceEntity,
                ControllerEntity = ResolveController(sourceEntity),
                Destination = info.m_Destination,
                CurrentEdge = ResolveCurrentEdge(sourceEntity),
                Methods = info.m_Methods,
                VisualizationKind = ClassifyVisualizationKind(sourceEntity),  // 交通分类
                NormalizedRouteKey = ComputeNormalizedRouteKey(m_WorkingEdges, info.m_Destination)  // 路线归一化键值
            };

            record.RemainingEdges.AddRange(m_WorkingEdges);
            result.Add(record);
        }

        // 聚合：将匹配源按可视化类型分组，再按路线键值合并，最终输出 9 个有序桶
        private List<RouteStatisticsBucket> Aggregate(List<MatchedPathSourceRecord> matchedSources)
        {
            // 桶映射：按可视化类型分组
            Dictionary<RouteVisualizationKind, RouteStatisticsBucket> bucketMap = new();
            // 行映射：按 (类型, 路线键值) 分组，用于桶内合并相同路线
            Dictionary<(RouteVisualizationKind Kind, ulong RouteKey), RouteStatisticsLineItem> lineMap = new();

            // 预初始化所有 9 个桶（保证无流量时也输出完整桶集合）
            for (int i = 0; i < RouteVisualizationKinds.Ordered.Length; i++)
            {
                RouteVisualizationKind kind = RouteVisualizationKinds.Ordered[i];
                bucketMap[kind] = new RouteStatisticsBucket
                {
                    Kind = kind
                };
            }

            // 遍历匹配源，分配到对应桶和行
            for (int i = 0; i < matchedSources.Count; i++)
            {
                MatchedPathSourceRecord source = matchedSources[i];

                if (!bucketMap.TryGetValue(source.VisualizationKind, out RouteStatisticsBucket bucket))
                {
                    bucket = new RouteStatisticsBucket
                    {
                        Kind = source.VisualizationKind
                    };
                    bucketMap.Add(source.VisualizationKind, bucket);
                }

                bucket.SourceCount++;

                // 按路线键值分组，相同路线的源合并为一行
                (RouteVisualizationKind, ulong) lineKey = (source.VisualizationKind, source.NormalizedRouteKey);
                if (!lineMap.TryGetValue(lineKey, out RouteStatisticsLineItem line))
                {
                    line = new RouteStatisticsLineItem
                    {
                        RouteKey = source.NormalizedRouteKey.ToString(),
                        SourceCount = 0,
                        SampleEdgeCount = source.RemainingEdges.Count,
                        SampleSourceIndex = source.SourceEntity.Index
                    };
                    lineMap.Add(lineKey, line);
                    bucket.Lines.Add(line);
                }

                line.SourceCount++;
            }

            // 按固定顺序输出桶，桶内行按 sourceCount 降序排列
            List<RouteStatisticsBucket> result = new(RouteVisualizationKinds.Ordered.Length);
            for (int i = 0; i < RouteVisualizationKinds.Ordered.Length; i++)
            {
                RouteVisualizationKind kind = RouteVisualizationKinds.Ordered[i];
                RouteStatisticsBucket bucket = bucketMap[kind];
                bucket.Lines.Sort((left, right) => right.SourceCount.CompareTo(left.SourceCount));
                result.Add(bucket);
            }

            return result;
        }

        // 判断路径源是否命中目标集：检测 PathElement、Target、CurrentLane、NavigationLane 四种方式
        private MatchKind MatchSourceReason(Entity source, RouteStatisticsTargetSet targetSet)
        {
            if (!m_EntityManager.Exists(source))
            {
                return MatchKind.None;
            }

            // 方式 1：PathOwner 持有 PathElement，检测 path element 的 target 是否在目标集中
            if (m_EntityManager.HasComponent<PathOwner>(source) && m_EntityManager.HasBuffer<PathElement>(source))
            {
                PathOwner pathOwner = m_EntityManager.GetComponentData<PathOwner>(source);
                DynamicBuffer<PathElement> pathElements = m_EntityManager.GetBuffer<PathElement>(source);
                int startIndex = math.clamp(pathOwner.m_ElementIndex, 0, pathElements.Length);

                for (int i = startIndex; i < pathElements.Length; i++)
                {
                    PathElement pathElement = pathElements[i];
                    if ((pathElement.m_Flags & PathElementFlags.Action) == 0 &&
                        targetSet.Targets.Contains(pathElement.m_Target))
                    {
                        return MatchKind.PathElementTarget;
                    }
                }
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

        // 公共交通闸门判断：有 CurrentVehicle 但无 TransformFrame 的源（纯逻辑实体）需要公共交通验证
        private bool NeedsPublicTransportGate(Entity source)
        {
            return m_EntityManager.HasComponent<CurrentVehicle>(source) &&
                   !m_EntityManager.HasBuffer<TransformFrame>(source);
        }

        // 递归展开子对象及其子结构
        private void AddSubObjects(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!m_EntityManager.Exists(entity) || !m_EntityManager.HasBuffer<Game.Objects.SubObject>(entity))
            {
                return;
            }

            DynamicBuffer<Game.Objects.SubObject> subObjects = m_EntityManager.GetBuffer<Game.Objects.SubObject>(entity);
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
            if (!m_EntityManager.Exists(entity) || !m_EntityManager.HasBuffer<Game.Net.SubNet>(entity))
            {
                return;
            }

            DynamicBuffer<Game.Net.SubNet> subNets = m_EntityManager.GetBuffer<Game.Net.SubNet>(entity);
            for (int i = 0; i < subNets.Length; i++)
            {
                AddSubLanes(subNets[i].m_SubNet, targetSet);
            }
        }

        // 展开子区域及其嵌套子结构
        private void AddSubAreas(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!m_EntityManager.Exists(entity) || !m_EntityManager.HasBuffer<Game.Areas.SubArea>(entity))
            {
                return;
            }

            DynamicBuffer<Game.Areas.SubArea> subAreas = m_EntityManager.GetBuffer<Game.Areas.SubArea>(entity);
            for (int i = 0; i < subAreas.Length; i++)
            {
                Entity area = subAreas[i].m_Area;
                AddSubLanes(area, targetSet);
                AddSubAreas(area, targetSet);  // 递归展开嵌套区域
            }
        }

        // 展开子车道：只加入具有有效 PathMethods 的子车道
        private void AddSubLanes(Entity entity, RouteStatisticsTargetSet targetSet)
        {
            if (!m_EntityManager.Exists(entity) || !m_EntityManager.HasBuffer<Game.Net.SubLane>(entity))
            {
                return;
            }

            DynamicBuffer<Game.Net.SubLane> subLanes = m_EntityManager.GetBuffer<Game.Net.SubLane>(entity);
            for (int i = 0; i < subLanes.Length; i++)
            {
                if (subLanes[i].m_PathMethods != 0)
                {
                    targetSet.Add(subLanes[i].m_SubLane);
                }
            }
        }

        // 构建剩余道路边列表：从起始索引开始提取非重复的道路边（跳过当前边）
        private bool TryBuildRemainingEdges(Entity source, int startIndex, List<Entity> edges)
        {
            edges.Clear();

            if (!m_EntityManager.HasBuffer<PathElement>(source))
            {
                return false;
            }

            DynamicBuffer<PathElement> elements = m_EntityManager.GetBuffer<PathElement>(source);
            Entity currentEdge = ResolveCurrentEdge(source);
            Entity lastEdge = Entity.Null;

            for (int i = startIndex; i < elements.Length; i++)
            {
                // 将 PathElement 的 target 解析为道路边；这是路径统计内部逻辑，不参与场景选择。
                Entity edge = ResolvePathTargetEdge(elements[i].m_Target);
                if (edge == Entity.Null || edge == lastEdge)
                {
                    continue;  // 跳过无效边和连续重复边
                }

                // 跳过当前所在边（只统计剩余路径）
                if (edges.Count == 0 && currentEdge != Entity.Null && edge == currentEdge)
                {
                    lastEdge = edge;
                    continue;
                }

                edges.Add(edge);
                lastEdge = edge;
            }

            return edges.Count > 0;
        }

        // 解析实体的控制器：有 Controller 组件时返回其控制器实体
        private Entity ResolveController(Entity source)
        {
            if (source == Entity.Null || !m_EntityManager.Exists(source) || !m_EntityManager.HasComponent<Controller>(source))
            {
                return Entity.Null;
            }

            Entity controller = m_EntityManager.GetComponentData<Controller>(source).m_Controller;
            return controller != Entity.Null && m_EntityManager.Exists(controller) ? controller : Entity.Null;
        }

        // 解析当前所在道路边：根据实体类型（人/车/火车/船/飞机）从对应 CurrentLane 提取
        private Entity ResolveCurrentEdge(Entity source)
        {
            if (source == Entity.Null || !m_EntityManager.Exists(source))
            {
                return Entity.Null;
            }

            if (m_EntityManager.HasComponent<HumanCurrentLane>(source))
            {
                return ResolvePathTargetEdge(m_EntityManager.GetComponentData<HumanCurrentLane>(source).m_Lane);
            }

            if (m_EntityManager.HasComponent<CarCurrentLane>(source))
            {
                return ResolvePathTargetEdge(m_EntityManager.GetComponentData<CarCurrentLane>(source).m_Lane);
            }

            if (m_EntityManager.HasComponent<TrainCurrentLane>(source))
            {
                TrainCurrentLane currentLane = m_EntityManager.GetComponentData<TrainCurrentLane>(source);
                // 火车优先使用前车道，为空时回退到后车道
                Entity lane = currentLane.m_Front.m_Lane != Entity.Null ? currentLane.m_Front.m_Lane : currentLane.m_Rear.m_Lane;
                return ResolvePathTargetEdge(lane);
            }

            if (m_EntityManager.HasComponent<WatercraftCurrentLane>(source))
            {
                return ResolvePathTargetEdge(m_EntityManager.GetComponentData<WatercraftCurrentLane>(source).m_Lane);
            }

            if (m_EntityManager.HasComponent<AircraftCurrentLane>(source))
            {
                return ResolvePathTargetEdge(m_EntityManager.GetComponentData<AircraftCurrentLane>(source).m_Lane);
            }

            return Entity.Null;
        }

        // 路线统计用：从 PathElement target 或 CurrentLane 逐层回溯到道路边。
        private Entity ResolvePathTargetEdge(Entity entity)
        {
            const int maxDepth = 16;
            Entity current = entity;

            for (int depth = 0; depth < maxDepth; depth++)
            {
                if (current == Entity.Null || !m_EntityManager.Exists(current))
                {
                    break;
                }

                if (IsRoadEdge(current))
                {
                    return current;
                }

                if (TryGetPathTargetParent(current, out Entity parent))
                {
                    current = parent;
                    continue;
                }

                break;
            }

            return Entity.Null;
        }

        private bool TryGetPathTargetParent(Entity entity, out Entity parent)
        {
            parent = Entity.Null;

            if (entity == Entity.Null || !m_EntityManager.Exists(entity))
            {
                return false;
            }

            if (m_EntityManager.HasComponent<Game.Tools.Temp>(entity))
            {
                Entity original = m_EntityManager.GetComponentData<Game.Tools.Temp>(entity).m_Original;
                if (IsUsablePathParent(entity, original))
                {
                    parent = original;
                    return true;
                }
            }

            if (m_EntityManager.HasComponent<Game.Common.Owner>(entity))
            {
                Entity owner = m_EntityManager.GetComponentData<Game.Common.Owner>(entity).m_Owner;
                if (IsUsablePathParent(entity, owner))
                {
                    parent = owner;
                    return true;
                }
            }

            if (m_EntityManager.HasComponent<Game.Common.Target>(entity))
            {
                Entity target = m_EntityManager.GetComponentData<Game.Common.Target>(entity).m_Target;
                if (IsUsablePathParent(entity, target))
                {
                    parent = target;
                    return true;
                }
            }

            return false;
        }

        private bool IsUsablePathParent(Entity entity, Entity parent)
        {
            return parent != Entity.Null &&
                   parent != entity &&
                   m_EntityManager.Exists(parent);
        }

        private bool IsRoadEdge(Entity entity)
        {
            return entity != Entity.Null &&
                   m_EntityManager.Exists(entity) &&
                   m_EntityManager.HasComponent<Game.Net.Edge>(entity);
        }

        // 计算路线归一化键值：基于目的地和剩余边的 Index/Version 做 FNV-1a 风格哈希
        private static ulong ComputeNormalizedRouteKey(List<Entity> edges, Entity destination)
        {
            unchecked
            {
                ulong hash = 1469598103934665603UL;  // FNV-1a 初始偏移值
                hash = (hash ^ (uint)destination.Index) * 1099511628211UL;
                hash = (hash ^ (uint)destination.Version) * 1099511628211UL;

                for (int i = 0; i < edges.Count; i++)
                {
                    hash = (hash ^ (uint)edges[i].Index) * 1099511628211UL;
                    hash = (hash ^ (uint)edges[i].Version) * 1099511628211UL;
                }

                return hash;
            }
        }

        // 交通分类主入口：按优先级从高到低判断（非车类 → 车类细分）
        private RouteVisualizationKind ClassifyVisualizationKind(Entity sourceEntity)
        {
            // 人类
            if (HasAnyClassificationComponent<Human>(sourceEntity))
            {
                return RouteVisualizationKind.Human;
            }

            // 船只
            if (HasAnyClassificationComponent<Watercraft>(sourceEntity))
            {
                return RouteVisualizationKind.Watercraft;
            }

            // 飞机
            if (HasAnyClassificationComponent<Aircraft>(sourceEntity))
            {
                return RouteVisualizationKind.Aircraft;
            }

            // 火车
            if (HasAnyClassificationComponent<Train>(sourceEntity))
            {
                return RouteVisualizationKind.Train;
            }

            // 自行车
            if (HasAnyClassificationComponent<Bicycle>(sourceEntity))
            {
                return RouteVisualizationKind.Bicycle;
            }

            // 车类细分：公共服务 → 公共交通 → 货运 → 私家车（依次判断，匹配即停）
            return ClassifyCarLikeEntity(sourceEntity);
        }

        // 车类细分：按"具体功能组件优先，普通 Car 兜底"的顺序判断
        private RouteVisualizationKind ClassifyCarLikeEntity(Entity sourceEntity)
        {
            // 公共服务车辆：救护车、消防车、垃圾车、灵车、维护车、警车、邮政车、囚车、道路维护、工程车
            if (HasAnyComponentOnClassificationEntities<Game.Vehicles.Ambulance, Game.Vehicles.FireEngine, Game.Vehicles.GarbageTruck, Game.Vehicles.Hearse, Game.Vehicles.MaintenanceVehicle, Game.Vehicles.ParkMaintenanceVehicle, Game.Vehicles.PoliceCar, Game.Vehicles.PostVan, Game.Vehicles.PrisonerTransport, Game.Vehicles.RoadMaintenanceVehicle, Game.Vehicles.WorkVehicle>(sourceEntity))
            {
                return RouteVisualizationKind.PublicService;
            }

            // 公共交通：公交车、客运、出租车
            if (HasAnyComponentOnClassificationEntities<Game.Vehicles.PublicTransport, PassengerTransport, Game.Vehicles.Taxi>(sourceEntity))
            {
                return RouteVisualizationKind.PublicTransport;
            }

            // 货运车辆：货运、配送卡车、货物配送车
            if (HasAnyComponentOnClassificationEntities<Game.Vehicles.CargoTransport, Game.Vehicles.DeliveryTruck, GoodsDeliveryVehicle>(sourceEntity))
            {
                return RouteVisualizationKind.CargoFreight;
            }

            // 私家车：有 PersonalCar 组件或普通 Car 组件
            if (HasAnyClassificationComponent<Game.Vehicles.PersonalCar>(sourceEntity) ||
                HasAnyClassificationComponent<Car>(sourceEntity))
            {
                return RouteVisualizationKind.PrivateCar;
            }

            // 对没有明确车辆标签但落入车类路径的实体，安全回退到私家车
            return RouteVisualizationKind.PrivateCar;
        }

        // 检查候选实体列表中是否存在指定组件（泛型单组件版本）
        private bool HasAnyClassificationComponent<T>(Entity sourceEntity)
            where T : unmanaged, IComponentData
        {
            List<Entity> candidates = GetClassificationCandidates(sourceEntity);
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
        private bool HasAnyComponentOnClassificationEntities<T1, T2, T3>(Entity sourceEntity)
            where T1 : unmanaged, IComponentData
            where T2 : unmanaged, IComponentData
            where T3 : unmanaged, IComponentData
        {
            List<Entity> candidates = GetClassificationCandidates(sourceEntity);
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
        private bool HasAnyComponentOnClassificationEntities<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10, T11>(Entity sourceEntity)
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
            List<Entity> candidates = GetClassificationCandidates(sourceEntity);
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
