using System;
using System.Diagnostics;
using System.IO;

namespace MCP.Core
{
    public enum LogLevel { Debug, Info, Warning, Error }

    /// <summary>
    /// Minimal thread-safe file logger: %AppData%\MCP\logs\mcp-YYYYMMDD.log.
    /// Deliberately dependency-free – logging frameworks are a common source of assembly
    /// version conflicts between add-ins loaded into the same Revit process.
    /// </summary>
    public static class Logger
    {
        private static readonly object Gate = new object();

        public static string LogDirectory { get; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "logs");

        public static LogLevel MinimumLevel { get; set; } =
#if DEBUG
            LogLevel.Debug;
#else
            LogLevel.Info;
#endif

        public static void Debug(string message) => Write(LogLevel.Debug, message);
        public static void Info(string message) => Write(LogLevel.Info, message);
        public static void Warn(string message) => Write(LogLevel.Warning, message);
        public static void Error(string message, Exception ex = null) =>
            Write(LogLevel.Error, ex == null ? message : message + Environment.NewLine + ex);

        public static void Write(LogLevel level, string message)
        {
            if (level < MinimumLevel) return;
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level,-7}] [T{Environment.CurrentManagedThreadId}] {message}";
            System.Diagnostics.Debug.WriteLine(line);
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(LogDirectory);
                    File.AppendAllText(Path.Combine(LogDirectory, $"mcp-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
                }
            }
            catch (Exception ex)
            {
                // Logging must never take Revit down.
                Trace.WriteLine("MCP logger failure: " + ex.Message);
            }
        }
    }
}
