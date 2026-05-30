using Colossal.Mathematics;
using Game;
using Game.Net;
using Game.Rendering;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Transit_Scope.code
{
    // 世界空间覆盖层系统：选择命中交给原版 ToolRaycastSystem，本系统只绘制模组自己的视觉反馈
    public partial class OverlaySystem : GameSystemBase
    {
        private SelectionToolSystem m_ToolSystem;
        private TrafficFlowSystem m_FlowSystem;
        private OverlayRenderSystem m_OverlayRenderSystem;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_ToolSystem = World.GetOrCreateSystemManaged<SelectionToolSystem>();
            m_FlowSystem = World.GetOrCreateSystemManaged<TrafficFlowSystem>();
            m_OverlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();

            Logger.Info("OverlaySystem 已启动，负责统计路线 overlay。");
        }

        protected override void OnUpdate()
        {
            OverlayRenderSystem.Buffer overlayBuffer = m_OverlayRenderSystem.GetBuffer(out JobHandle bufferHandle);
            bufferHandle.Complete();

            DrawRoadHoverOverlay(overlayBuffer);
            DrawRouteStatisticsOverlay(overlayBuffer);
        }

        private void DrawRoadHoverOverlay(OverlayRenderSystem.Buffer overlayBuffer)
        {
            if (m_ToolSystem == null || !m_ToolSystem.ShouldRenderRoadHoverOverlay)
            {
                return;
            }

            Entity hoveredEntity = m_ToolSystem.HoveredEntity;
            if (hoveredEntity == Entity.Null ||
                !EntityManager.Exists(hoveredEntity) ||
                !EntityManager.HasComponent<Curve>(hoveredEntity))
            {
                return;
            }

            Curve curveData = EntityManager.GetComponentData<Curve>(hoveredEntity);
            float roadWidth = GetRoadVisualWidth(hoveredEntity);

            OverlayHelpers.DrawCurve(
                overlayBuffer,
                curveData.m_Bezier,
                Color.clear,
                OverlayColors.MainFill,
                0.01f,
                roadWidth + OverlayColors.RoadFillPadding);

            OverlayHelpers.DrawCurve(
                overlayBuffer,
                curveData.m_Bezier,
                OverlayColors.MainOutline,
                Color.clear,
                OverlayColors.RoadOutlineWidth,
                roadWidth + OverlayColors.RoadOutlinePadding);
        }

        // 绘制统计路线覆盖层：根据经过次数调整线宽
        private void DrawRouteStatisticsOverlay(OverlayRenderSystem.Buffer overlayBuffer)
        {
            if (m_FlowSystem == null || m_FlowSystem.CurrentRouteEdgeWeights.Count == 0)
            {
                return;
            }

            foreach (var pair in m_FlowSystem.CurrentRouteEdgeWeights)
            {
                Entity edgeEntity = pair.Key;
                if (edgeEntity == Entity.Null ||
                    !EntityManager.Exists(edgeEntity) ||
                    !EntityManager.HasComponent<Curve>(edgeEntity))
                {
                    continue;
                }

                Curve curveData = EntityManager.GetComponentData<Curve>(edgeEntity);
                float roadWidth = GetRoadVisualWidth(edgeEntity);
                float routeWidth = roadWidth + OverlayColors.RoutePadding + math.min(8f, math.sqrt(math.max(1, pair.Value)) * 1.2f);

                OverlayHelpers.DrawCurve(
                    overlayBuffer,
                    curveData.m_Bezier,
                    OverlayColors.RouteOutline,
                    OverlayColors.RouteFill,
                    OverlayColors.RouteOutlineWidth,
                    routeWidth);
            }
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
            float startWidth = math.distance(edgeGeometry.m_Start.m_Left.a, edgeGeometry.m_Start.m_Right.a);
            float endWidth = math.distance(edgeGeometry.m_End.m_Left.d, edgeGeometry.m_End.m_Right.d);
            return math.max(2f, (startWidth + endWidth) * 0.5f);
        }
    }
}
