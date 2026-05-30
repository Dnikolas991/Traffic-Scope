using Game;
using Game.Modding;
using Game.SceneFlow;

namespace Transit_Scope.code
{
    // 模组入口类：实现 IMod 接口，管理模组的生命周期（启动与卸载）
    public class Mod : IMod
    {
        // 模组加载入口：注册所有子系统到对应的更新阶段
        public void OnLoad(UpdateSystem updateSystem)
        {
            Logger.Info("Transit Scope 启动");

            // 选择工具注册为 ToolUpdate 阶段，确保每帧处理用户输入
            updateSystem.UpdateAt<SelectionToolSystem>(SystemUpdatePhase.ToolUpdate);
            // UI 桥接注册为 UIUpdate 阶段，负责前后端数据同步与绑定
            updateSystem.UpdateAt<UIBridgeSystem>(SystemUpdatePhase.UIUpdate);
            // 选择主控逻辑注册为 UIUpdate 阶段，驱动统计刷新并推送面板
            updateSystem.UpdateAt<SelectionSystem>(SystemUpdatePhase.UIUpdate);
            // 高亮覆盖层注册为 UIUpdate 阶段，绘制悬停反馈视觉
            updateSystem.UpdateAt<OverlaySystem>(SystemUpdatePhase.UIUpdate);

            // 验证模组资源加载成功，输出当前资源路径
            if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
            {
                Logger.Info($"Current mod asset at {asset.path}");
                Logger.Info("Transit Scope 完成注册");
            }
        }

        // 模组卸载入口：清理资源并输出关闭日志
        public void OnDispose()
        {
            Logger.Info("Transit Scope 关闭");
        }
    }
}
