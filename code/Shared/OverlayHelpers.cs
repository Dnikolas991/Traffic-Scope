using Colossal.Mathematics;
using Game.Rendering;
using Unity.Mathematics;
using UnityEngine;

namespace Transit_Scope.code
{
    // Overlay 绘制辅助函数：封装世界空间曲线、线段和建筑 3D 轮廓的绘制逻辑
    internal static class OverlayHelpers
    {
        // 投影样式标志（跟随世界空间移动）
        public static readonly OverlayRenderSystem.StyleFlags Projected = OverlayRenderSystem.StyleFlags.Projected;
        // 固定样式标志（屏幕空间固定）
        public static readonly OverlayRenderSystem.StyleFlags Fixed = 0;

        // 绘制贝塞尔曲线覆盖层：填充色 + 描边色沿曲线展开
        public static void DrawCurve(
            OverlayRenderSystem.Buffer buffer,
            Bezier4x3 curve,
            Color outlineColor,
            Color fillColor,
            float outlineWidth,
            float curveWidth)
        {
            buffer.DrawCurve(
                outlineColor,
                fillColor,
                outlineWidth,
                Projected,
                curve,
                curveWidth,
                1f);
        }

        // 绘制 3D 线段：可指定是否跟随世界空间投影
        public static void DrawLine(
            OverlayRenderSystem.Buffer buffer,
            Line3.Segment line,
            Color color,
            float width,
            bool projected)
        {
            buffer.DrawLine(
                color,
                color,
                width,
                projected ? Projected : Fixed,
                line,
                width,
                new float2());
        }

        // 构建建筑的 3D 轮廓线段数组：基于 Transform 和局部包围盒生成 12 条边
        public static Line3.Segment[] GetBuilding3DOutline(Game.Objects.Transform transform, Bounds3 localBounds, float expand)
        {
            // 扩展包围盒尺寸
            float3 min = localBounds.min - new float3(expand, expand, expand);
            float3 max = localBounds.max + new float3(expand, expand, expand);

            // 生成立方体 8 个顶点
            float3[] vertices = new float3[8];
            vertices[0] = new float3(min.x, min.y, min.z);
            vertices[1] = new float3(max.x, min.y, min.z);
            vertices[2] = new float3(max.x, min.y, max.z);
            vertices[3] = new float3(min.x, min.y, max.z);
            vertices[4] = new float3(min.x, max.y, min.z);
            vertices[5] = new float3(max.x, max.y, min.z);
            vertices[6] = new float3(max.x, max.y, max.z);
            vertices[7] = new float3(min.x, max.y, max.z);

            // 将顶点从局部空间转换到世界空间
            for (int index = 0; index < vertices.Length; index++)
            {
                vertices[index] = transform.m_Position + math.mul(transform.m_Rotation, vertices[index]);
            }

            // 生成 12 条边：底面 4 条 + 顶面 4 条 + 侧边 4 条
            return new[]
            {
                new Line3.Segment(vertices[0], vertices[1]),
                new Line3.Segment(vertices[1], vertices[2]),
                new Line3.Segment(vertices[2], vertices[3]),
                new Line3.Segment(vertices[3], vertices[0]),
                new Line3.Segment(vertices[4], vertices[5]),
                new Line3.Segment(vertices[5], vertices[6]),
                new Line3.Segment(vertices[6], vertices[7]),
                new Line3.Segment(vertices[7], vertices[4]),
                new Line3.Segment(vertices[0], vertices[4]),
                new Line3.Segment(vertices[1], vertices[5]),
                new Line3.Segment(vertices[2], vertices[6]),
                new Line3.Segment(vertices[3], vertices[7])
            };
        }
    }
}
