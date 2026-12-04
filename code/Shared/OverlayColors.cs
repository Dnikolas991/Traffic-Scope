using UnityEngine;

namespace Transit_Scope.code
{
    // Overlay 颜色和尺寸参数：集中管理覆盖层渲染相关的颜色和宽度常量
    internal static class OverlayColors
    {
        // Indexed by RouteVisualizationKind. The panel receives these same colors in its payload.
        private static readonly Color32[] RouteColors =
        {
            new(255, 152, 0, 255), new(33, 150, 243, 255), new(0, 188, 212, 255),
            new(244, 67, 54, 255), new(63, 81, 181, 255), new(233, 30, 99, 255),
            new(156, 39, 176, 255), new(76, 175, 80, 255), new(255, 241, 118, 255)
        };

        internal static Color RouteColor(RouteVisualizationKind kind) => RouteColors[(int)kind];
        internal static string RouteHex(RouteVisualizationKind kind)
        {
            Color32 color = RouteColors[(int)kind];
            return $"#{color.r:X2}{color.g:X2}{color.b:X2}";
        }

        // 主体轮廓色（亮青蓝色，高不透明度）
        public static readonly Color MainOutline = new(0.00f, 0.75f, 1.00f, 0.95f);
        // 主体填充色（青蓝色，低不透明度）
        public static readonly Color MainFill = new(0.00f, 0.65f, 1.00f, 0.12f);

        // 路线覆盖层轮廓色（浅青蓝，较低不透明度）
        public static readonly Color RouteOutline = new(0.10f, 0.90f, 0.95f, 0.45f);
        // 路线覆盖层填充色（浅青蓝，极低不透明度）
        public static readonly Color RouteFill = new(0.10f, 0.90f, 0.95f, 0.08f);

        // 道路轮廓线宽度
        public const float RoadOutlineWidth = 1.2f;
        // 道路填充边距（填充层比实际道路宽的扩展量）
        public const float RoadFillPadding = 4.5f;
        // 道路轮廓边距（轮廓层比实际道路宽的扩展量）
        public const float RoadOutlinePadding = 0.8f;

        // 路线覆盖层轮廓宽度
        public const float RouteOutlineWidth = 0.8f;
        // 路线覆盖层边距
        public const float RoutePadding = 2.4f;

        // 建筑轮廓线宽度
        public const float BuildingOutlineWidth = 1.5f;
        // 建筑包围盒扩展量
        public const float BuildingExpand = 0.15f;
    }
}
