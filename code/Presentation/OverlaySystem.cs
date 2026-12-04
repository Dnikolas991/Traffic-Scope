using Colossal.Mathematics;
using Game;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Transit_Scope.code
{
    // Draws cached route bands and the active hover highlight.
    public partial class OverlaySystem : GameSystemBase
    {
        private SelectionToolSystem m_ToolSystem;
        private TrafficFlowSystem m_FlowSystem;
        private RouteBandRenderer m_Routes;
        private PrefabSystem m_Prefabs;
        private RenderingSystem m_Rendering;
        private EntityQuery m_Config;
        private OverlayRenderSystem m_OverlayRenderSystem;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Routes = new RouteBandRenderer();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Rendering = World.GetOrCreateSystemManaged<RenderingSystem>();
            m_Config = GetEntityQuery(ComponentType.ReadOnly<RouteConfigurationData>());
            m_FlowSystem = World.GetOrCreateSystemManaged<TrafficFlowSystem>();
            m_ToolSystem = World.GetOrCreateSystemManaged<SelectionToolSystem>();
            m_OverlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();

            Logger.Info("OverlaySystem 已启动，仅绘制悬停高亮。");
        }

        protected override void OnDestroy()
        {
            m_Routes.Dispose();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            // 获取 Overlay 渲染缓冲区并等待作业完成
            if (!m_ToolSystem.IsSelecting)
            {
                m_Routes.Clear();
                return;
            }


            var snapshot = m_FlowSystem.CurrentSnapshot;
            if (snapshot != null && snapshot.Context.SelectedEntity == m_ToolSystem.SelectedSourceEntity &&
                EntityManager.Exists(snapshot.Context.SelectedEntity) &&
                !EntityManager.HasComponent<Game.Common.Deleted>(snapshot.Context.SelectedEntity))
            {
                if (!m_Config.IsEmptyIgnoreFilter)
                {
                    m_Routes.SetSnapshot(snapshot, m_Config.GetSingleton<RouteConfigurationData>(), m_Prefabs);
                    m_Routes.UpdatePositions(EntityManager, m_Rendering);
                }
                else m_Routes.Clear();
            }
            else m_Routes.Clear();
            if (m_ToolSystem.ShouldRenderHoverOverlay)
            {
                var overlayBuffer = m_OverlayRenderSystem.GetBuffer(out JobHandle handle);
                handle.Complete();
                DrawHoveredOverlay(overlayBuffer);
            }
        }

        // 绘制悬停覆盖层：根据悬停类型分发到对应的绘制函数
        private void DrawHoveredOverlay(OverlayRenderSystem.Buffer overlayBuffer)
        {
            if (m_ToolSystem == null || !m_ToolSystem.ShouldRenderHoverOverlay)
                return;

            Entity hoveredEntity = m_ToolSystem.HoveredEntity;
            SelectionToolSystem.SelectionKind hoveredKind = m_ToolSystem.HoveredKind;

            if (hoveredEntity == Entity.Null || !EntityManager.Exists(hoveredEntity))
                return;

            if (hoveredKind == SelectionToolSystem.SelectionKind.Road)
                DrawRoadHover(overlayBuffer, hoveredEntity);
            else if (hoveredKind == SelectionToolSystem.SelectionKind.Building)
                DrawBuildingHover(overlayBuffer, hoveredEntity);
        }

        // 绘制道路悬停高亮：填充色 + 描边，沿贝塞尔曲线绘制
        private void DrawRoadHover(OverlayRenderSystem.Buffer overlayBuffer, Entity edgeEntity)
        {
            if (!EntityManager.HasComponent<Curve>(edgeEntity))
            {
                return;
            }

            Curve curveData = EntityManager.GetComponentData<Curve>(edgeEntity);
            float roadWidth = GetRoadVisualWidth(edgeEntity);

            // 绘制填充层（半透明蓝色填充）
            OverlayHelpers.DrawCurve(
                overlayBuffer,
                curveData.m_Bezier,
                Color.clear,
                OverlayColors.MainFill,
                0.01f,
                roadWidth + OverlayColors.RoadFillPadding);

            // 绘制描边层（较亮蓝色轮廓）
            OverlayHelpers.DrawCurve(
                overlayBuffer,
                curveData.m_Bezier,
                OverlayColors.MainOutline,
                Color.clear,
                OverlayColors.RoadOutlineWidth,
                roadWidth + OverlayColors.RoadOutlinePadding);
        }

        // 绘制建筑悬停高亮：参考 MoveIt 的 CalculateBuildingRectangleLines，
        // 在建筑底面绘制蓝色矩形线框（四条边），跟随 Transform 旋转。
        private void DrawBuildingHover(OverlayRenderSystem.Buffer overlayBuffer, Entity buildingEntity)
        {
            if (!EntityManager.HasComponent<Game.Objects.Transform>(buildingEntity))
                return;

            Game.Objects.Transform transform = EntityManager.GetComponentData<Game.Objects.Transform>(buildingEntity);
            float3 halfSize = GetBuildingHalfSize(buildingEntity);
            float lineWidth = OverlayColors.BuildingOutlineWidth;

            float3 position = transform.m_Position;
            quaternion q = transform.m_Rotation;

            // 四条边：左、右、后、前（参考 MoveIt DrawTools.CalculateBuildingRectangleLines）
            float3 a, b;
            Line3.Segment[] segments = new Line3.Segment[4];

            // 左侧边：(-halfSize.x, halfSize.y, -halfSize.z) → (halfSize.x, halfSize.y, -halfSize.z)
            // 需内缩 lineWidth/2，前后缩 lineWidth
            a = new float3(halfSize.x, halfSize.y, -halfSize.z);
            a.x -= lineWidth / 2f;
            a.z += lineWidth;
            a = RotateAroundPivot(position, q, a);
            b = halfSize;
            b.x -= lineWidth / 2f;
            b.z -= lineWidth;
            b = RotateAroundPivot(position, q, b);
            segments[0] = new Line3.Segment(a, b);

            // 右侧边
            a = -halfSize;
            a.x += lineWidth / 2f;
            a.z += lineWidth;
            a = RotateAroundPivot(position, q, a);
            b = new float3(-halfSize.x, halfSize.y, halfSize.z);
            b.x += lineWidth / 2f;
            b.z -= lineWidth;
            b = RotateAroundPivot(position, q, b);
            segments[1] = new Line3.Segment(a, b);

            // 后侧边
            a = -halfSize;
            a.z += lineWidth / 2f;
            a = RotateAroundPivot(position, q, a);
            b = new float3(halfSize.x, halfSize.y, -halfSize.z);
            b.z += lineWidth / 2f;
            b = RotateAroundPivot(position, q, b);
            segments[2] = new Line3.Segment(a, b);

            // 前侧边
            a = new float3(-halfSize.x, halfSize.y, halfSize.z);
            a.z -= lineWidth / 2f;
            a = RotateAroundPivot(position, q, a);
            b = halfSize;
            b.z -= lineWidth / 2f;
            b = RotateAroundPivot(position, q, b);
            segments[3] = new Line3.Segment(a, b);

            for (int i = 0; i < segments.Length; i++)
            {
                overlayBuffer.DrawLine(OverlayColors.MainOutline, OverlayColors.MainOutline,
                    OverlayColors.BuildingOutlineWidth, OverlayRenderSystem.StyleFlags.Projected,
                    segments[i], OverlayColors.BuildingOutlineWidth, default);
            }
        }

        private static float3 RotateAroundPivot(float3 position, quaternion q, float3 offset)
        {
            return position + math.mul(q, offset);
        }

        // 获取建筑半尺寸：优先 BuildingExtensionData → BuildingData，乘以 4（lot 单位 → 米）
        private float3 GetBuildingHalfSize(Entity entity)
        {
            if (EntityManager.HasComponent<PrefabRef>(entity))
            {
                Entity prefabEntity = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                if (prefabEntity != Entity.Null)
                {
                    if (EntityManager.HasComponent<BuildingExtensionData>(prefabEntity))
                    {
                        BuildingExtensionData data = EntityManager.GetComponentData<BuildingExtensionData>(prefabEntity);
                        return new float3(data.m_LotSize.x * 4f, 0f, data.m_LotSize.y * 4f);
                    }
                    if (EntityManager.HasComponent<BuildingData>(prefabEntity))
                    {
                        BuildingData data = EntityManager.GetComponentData<BuildingData>(prefabEntity);
                        return new float3(data.m_LotSize.x * 4f, 0f, data.m_LotSize.y * 4f);
                    }
                }
            }
            return new float3(8f, 0f, 8f); // 默认 16m×16m 建筑
        }

        // 获取道路视觉宽度：从 EdgeGeometry 计算起止宽度的平均值，最小 2 单位
        private float GetRoadVisualWidth(Entity edgeEntity)
        {
            const float fallbackWidth = 8.0f;

            if (!EntityManager.HasComponent<EdgeGeometry>(edgeEntity))
            {
                return fallbackWidth;
            }

            EdgeGeometry edgeGeometry = EntityManager.GetComponentData<EdgeGeometry>(edgeEntity);
            // 计算道路起点宽度（左右边距离）
            float startWidth = math.distance(edgeGeometry.m_Start.m_Left.a, edgeGeometry.m_Start.m_Right.a);
            // 计算道路终点宽度
            float endWidth = math.distance(edgeGeometry.m_End.m_Left.d, edgeGeometry.m_End.m_Right.d);
            // 取平均宽度，最小不低于 2
            return math.max(2f, (startWidth + endWidth) * 0.5f);
        }
    }
}
