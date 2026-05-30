using System;
using Colossal.Logging;

namespace Transit_Scope
{
    // 统一日志工具类：封装 Colossal.Logging，提供安全的日志输出，防止日志异常中断游戏更新循环
    public static class Logger
    {
        // 全局日志实例，使用模组名称作为 logger 标识
        private static readonly ILog _log = LogManager.GetLogger(nameof(Transit_Scope));

        // 输出信息级别日志
        public static void Info(string message)
        {
            SafeLog(log => log.Info(message));
        }

        // 输出错误级别日志
        public static void Error(string message)
        {
            SafeLog(log => log.Error(message));
        }

        // 输出警告级别日志
        public static void Warning(string message)
        {
            SafeLog(log => log.Warn(message));
        }

        // 安全日志包装：捕获 Colossal.Logging 内部可能抛出的异常，避免崩溃影响模拟循环
        private static void SafeLog(Action<ILog> write)
        {
            if (write == null || _log == null)
            {
                return;
            }

            try
            {
                write(_log);
            }
            catch
            {
                // Colossal.Logging 可能在 Unity 日志处理器中抛出异常，此处静默吞掉，保证模拟更新不被中断
            }
        }
    }
}
