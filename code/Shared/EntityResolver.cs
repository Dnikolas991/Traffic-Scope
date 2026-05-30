using System.Collections.Generic;
using Unity.Entities;

namespace Transit_Scope.code
{
    // 实体解析器：统一处理命中实体到业务实体（道路边/建筑）的还原，处理子实体、Temp 实体和 Owner 链
    internal static class EntityResolver
    {
        // Owner 链最大遍历深度，防止循环引用导致死循环
        private const int MaxOwnerTraversalDepth = 8;

        // 判断实体是否为有效道路边（存在且具有 Edge 组件）
        public static bool IsRoad(EntityManager entityManager, Entity entity)
        {
            return entity != Entity.Null &&
                   entityManager.Exists(entity) &&
                   entityManager.HasComponent<Game.Net.Edge>(entity);
        }

        // 判断实体是否为有效建筑（存在、非道路边、有 PrefabRef 且具有 Building 或 Transform 组件）
        public static bool IsBuilding(EntityManager entityManager, Entity entity)
        {
            if (entity == Entity.Null || !entityManager.Exists(entity))
            {
                return false;
            }

            // 排除道路边
            if (entityManager.HasComponent<Game.Net.Edge>(entity))
            {
                return false;
            }

            return entityManager.HasComponent<Game.Prefabs.PrefabRef>(entity) &&
                   (entityManager.HasComponent<Game.Buildings.Building>(entity) ||
                    entityManager.HasComponent<Game.Objects.Transform>(entity));
        }

        // 解析道路边实体：依次尝试直接命中、Owner 链、Temp 实体的原始实体
        public static Entity ResolveRoadEdge(EntityManager entityManager, Entity entity)
        {
            if (entity == Entity.Null || !entityManager.Exists(entity))
            {
                return Entity.Null;
            }

            // 直接命中道路边
            if (entityManager.HasComponent<Game.Net.Edge>(entity))
            {
                return entity;
            }

            // 沿 Owner 链查找道路边
            Entity ownerRoot = ResolveOwnerRoot(entityManager, entity);
            if (ownerRoot != Entity.Null && entityManager.HasComponent<Game.Net.Edge>(ownerRoot))
            {
                return ownerRoot;
            }

            // 如果是临时构造实体，检查其原始实体的 Owner 链
            if (entityManager.HasComponent<Game.Tools.Temp>(entity))
            {
                Game.Tools.Temp temp = entityManager.GetComponentData<Game.Tools.Temp>(entity);
                if (temp.m_Original != Entity.Null)
                {
                    Entity originalOwnerRoot = ResolveOwnerRoot(entityManager, temp.m_Original);
                    if (originalOwnerRoot != Entity.Null && entityManager.HasComponent<Game.Net.Edge>(originalOwnerRoot))
                    {
                        return originalOwnerRoot;
                    }
                }
            }

            return Entity.Null;
        }

        // 解析建筑实体：尝试直接命中 → 检查 Temp 原始实体 → Attached 链 → Owner/Target 链
        public static Entity ResolveBuildingEntity(EntityManager entityManager, Entity entity)
        {
            if (entity == Entity.Null || !entityManager.Exists(entity))
            {
                return Entity.Null;
            }

            // 先尝试从当前实体及其关联链解析建筑
            Entity resolved = ResolveBuildingCandidate(entityManager, entity);
            if (resolved != Entity.Null)
            {
                return resolved;
            }

            // 如果是临时构造实体，检查其原始实体
            if (entityManager.HasComponent<Game.Tools.Temp>(entity))
            {
                Game.Tools.Temp temp = entityManager.GetComponentData<Game.Tools.Temp>(entity);
                resolved = ResolveBuildingCandidate(entityManager, temp.m_Original);
                if (resolved != Entity.Null)
                {
                    return resolved;
                }
            }

            return Entity.Null;
        }

        // 解析 Owner 链根实体（公开版本），供外部直接调用
        public static Entity ResolveOwnerRootEntity(EntityManager entityManager, Entity entity)
        {
            if (entity == Entity.Null || !entityManager.Exists(entity))
            {
                return Entity.Null;
            }

            return ResolveOwnerRoot(entityManager, entity);
        }

        // 收集建筑高亮所需的所有子实体：递归展开 SubObject、InstalledUpgrade 和 Attachment
        public static List<Entity> CollectBuildingHighlightEntities(EntityManager entityManager, Entity buildingEntity)
        {
            List<Entity> result = new();
            if (buildingEntity == Entity.Null || !entityManager.Exists(buildingEntity))
            {
                return result;
            }

            // 先找到建筑聚合根，再递归收集所有高亮实体
            Entity aggregateRoot = ResolveBuildingAggregateRoot(entityManager, buildingEntity);
            HashSet<Entity> visited = new();
            AddBuildingHighlightEntityRecursive(entityManager, aggregateRoot, visited, result);
            return result;
        }

        // 沿 Owner 链向上遍历，返回最顶层非空的 Owner 实体
        private static Entity ResolveOwnerRoot(EntityManager entityManager, Entity entity)
        {
            Entity current = entity;

            for (int depth = 0; depth < MaxOwnerTraversalDepth; depth++)
            {
                if (current == Entity.Null ||
                    !entityManager.Exists(current) ||
                    !entityManager.HasComponent<Game.Common.Owner>(current))
                {
                    break;
                }

                Game.Common.Owner owner = entityManager.GetComponentData<Game.Common.Owner>(current);
                if (owner.m_Owner == Entity.Null || !entityManager.Exists(owner.m_Owner))
                {
                    break;
                }

                current = owner.m_Owner;
            }

            return current;
        }

        // 沿 Target 链向上遍历，返回最顶层目标实体
        private static Entity ResolveTargetRoot(EntityManager entityManager, Entity entity)
        {
            Entity current = entity;

            for (int depth = 0; depth < MaxOwnerTraversalDepth; depth++)
            {
                if (current == Entity.Null ||
                    !entityManager.Exists(current) ||
                    !entityManager.HasComponent<Game.Common.Target>(current))
                {
                    break;
                }

                Entity target = entityManager.GetComponentData<Game.Common.Target>(current).m_Target;
                if (target == Entity.Null || !entityManager.Exists(target))
                {
                    break;
                }

                current = target;
            }

            return current;
        }

        // 沿 Attached 链向上遍历，返回最顶层父实体
        private static Entity ResolveAttachedRoot(EntityManager entityManager, Entity entity)
        {
            Entity current = entity;

            for (int depth = 0; depth < MaxOwnerTraversalDepth; depth++)
            {
                if (current == Entity.Null ||
                    !entityManager.Exists(current) ||
                    !entityManager.HasComponent<Game.Objects.Attached>(current))
                {
                    break;
                }

                Entity parent = entityManager.GetComponentData<Game.Objects.Attached>(current).m_Parent;
                if (parent == Entity.Null || !entityManager.Exists(parent))
                {
                    break;
                }

                current = parent;
            }

            return current;
        }

        // 建筑候选解析：依次尝试自身 → Attached 链根 → Owner 链根 → Target 链根 → 交叉组合
        private static Entity ResolveBuildingCandidate(EntityManager entityManager, Entity entity)
        {
            // 直接命中
            if (IsBuilding(entityManager, entity))
            {
                return entity;
            }

            // Attached 链根
            Entity attachedRoot = ResolveAttachedRoot(entityManager, entity);
            if (IsBuilding(entityManager, attachedRoot))
            {
                return attachedRoot;
            }

            // Owner 链根
            Entity ownerRoot = ResolveOwnerRoot(entityManager, entity);
            if (IsBuilding(entityManager, ownerRoot))
            {
                return ownerRoot;
            }

            // Target 链根
            Entity targetRoot = ResolveTargetRoot(entityManager, entity);
            if (IsBuilding(entityManager, targetRoot))
            {
                return targetRoot;
            }

            // Attached 链根的 Owner
            Entity ownerOfAttachedRoot = ResolveOwnerRoot(entityManager, attachedRoot);
            if (IsBuilding(entityManager, ownerOfAttachedRoot))
            {
                return ownerOfAttachedRoot;
            }

            // Target 链根的 Owner
            Entity ownerOfTargetRoot = ResolveOwnerRoot(entityManager, targetRoot);
            if (IsBuilding(entityManager, ownerOfTargetRoot))
            {
                return ownerOfTargetRoot;
            }

            // Owner 链根的 Attached
            Entity attachedOfOwnerRoot = ResolveAttachedRoot(entityManager, ownerRoot);
            if (IsBuilding(entityManager, attachedOfOwnerRoot))
            {
                return attachedOfOwnerRoot;
            }

            // Target 链根的 Attached
            Entity attachedOfTargetRoot = ResolveAttachedRoot(entityManager, targetRoot);
            if (IsBuilding(entityManager, attachedOfTargetRoot))
            {
                return attachedOfTargetRoot;
            }

            return Entity.Null;
        }

        // 建筑聚合根解析：从候选建筑出发，继续沿 Owner/Attached 链向上查找，直到链尽头
        private static Entity ResolveBuildingAggregateRoot(EntityManager entityManager, Entity entity)
        {
            Entity best = ResolveBuildingCandidate(entityManager, entity);
            if (best == Entity.Null)
            {
                return entity;
            }

            Entity current = best;
            for (int depth = 0; depth < MaxOwnerTraversalDepth; depth++)
            {
                // 沿 Owner 链向上，查找更大的建筑聚合体
                Entity next = ResolveOwnerRoot(entityManager, current);
                if (next != Entity.Null && next != current)
                {
                    Entity ownerBuilding = ResolveBuildingCandidate(entityManager, next);
                    if (ownerBuilding != Entity.Null && ownerBuilding != current)
                    {
                        current = ownerBuilding;
                        continue;
                    }
                }

                // 沿 Attached 链向上，查找更大的建筑聚合体
                Entity attached = ResolveAttachedRoot(entityManager, current);
                if (attached != Entity.Null && attached != current)
                {
                    Entity attachedBuilding = ResolveBuildingCandidate(entityManager, attached);
                    if (attachedBuilding != Entity.Null && attachedBuilding != current)
                    {
                        current = attachedBuilding;
                        continue;
                    }
                }

                break;  // 无更大的聚合体则停止
            }

            return current;
        }

        // 递归收集高亮实体：遍历实体及其子对象、升级、附件，收集所有非道路边的 PrefabRef 实体
        private static void AddBuildingHighlightEntityRecursive(
            EntityManager entityManager,
            Entity entity,
            HashSet<Entity> visited,
            List<Entity> result)
        {
            // 空实体、不存在、已访问则跳过
            if (entity == Entity.Null || !entityManager.Exists(entity) || !visited.Add(entity))
            {
                return;
            }

            // 有 PrefabRef 且非道路边则加入结果
            if (entityManager.HasComponent<Game.Prefabs.PrefabRef>(entity) &&
                !entityManager.HasComponent<Game.Net.Edge>(entity))
            {
                result.Add(entity);
            }

            // 递归处理子对象
            if (entityManager.HasBuffer<Game.Objects.SubObject>(entity))
            {
                DynamicBuffer<Game.Objects.SubObject> subObjects = entityManager.GetBuffer<Game.Objects.SubObject>(entity);
                for (int i = 0; i < subObjects.Length; i++)
                {
                    AddBuildingHighlightEntityRecursive(entityManager, subObjects[i].m_SubObject, visited, result);
                }
            }

            // 递归处理已安装的升级
            if (entityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(entity))
            {
                DynamicBuffer<Game.Buildings.InstalledUpgrade> upgrades = entityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(entity);
                for (int i = 0; i < upgrades.Length; i++)
                {
                    AddBuildingHighlightEntityRecursive(entityManager, upgrades[i].m_Upgrade, visited, result);
                }
            }

            // 递归处理附件
            if (entityManager.HasComponent<Game.Objects.Attachment>(entity))
            {
                Entity attached = entityManager.GetComponentData<Game.Objects.Attachment>(entity).m_Attached;
                AddBuildingHighlightEntityRecursive(entityManager, attached, visited, result);
            }
        }
    }
}
