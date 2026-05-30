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
    // 世界空间覆盖层系统：仅负责绘制悬停高亮反馈，选中态视觉效果交给原版游戏处理
    public partial class OverlaySystem : GameSystemBase
    {
        private SelectionToolSystem m_ToolSystem;
        private OverlayRenderSystem m_OverlayRenderSystem;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_ToolSystem = World.GetOrCreateSystemManaged<SelectionToolSystem>();
            m_OverlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();

            Logger.Info("OverlaySystem 已启动，仅绘制悬停高亮。");
        }

        protected override void OnUpdate()
        {
            // 获取 Overlay 渲染缓冲区并等待作业完成
            OverlayRenderSystem.Buffer overlayBuffer = m_OverlayRenderSystem.GetBuffer(out JobHandle bufferHandle);
            bufferHandle.Complete();

            DrawHoveredOverlay(overlayBuffer);
        }

        // 绘制悬停覆盖层：根据悬停类型分发到对应的绘制函数
        private void DrawHoveredOverlay(OverlayRenderSystem.Buffer overlayBuffer)
        {
            if (m_ToolSystem == null || !m_ToolSystem.ShouldRenderHoverOverlay)
            {
                return;
            }

            Entity hoveredEntity = m_ToolSystem.HoveredEntity;
            SelectionToolSystem.SelectionKind hoveredKind = m_ToolSystem.HoveredKind;

            if (hoveredEntity == Entity.Null || !EntityManager.Exists(hoveredEntity))
            {
                return;
            }

            if (hoveredKind == SelectionToolSystem.SelectionKind.Road)
            {
                DrawRoadHover(overlayBuffer, hoveredEntity);
            }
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
