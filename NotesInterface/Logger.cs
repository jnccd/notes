using log4net;
using log4net.Config;
using log4net.Repository.Hierarchy;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Notes.Interface
{
    public enum LogLevel { Debug, Info, Warn, Error, Fatal }

    /// <summary>
    /// A minimalistic wrapper for log4net
    /// </summary>
    public static class Logger
    {
        /// <summary>
        /// Folder this app keeps its files in: the config, its backup and the log file.
        /// </summary>
        /// <remarks>
        /// GetFolderPath(LocalApplicationData) already names the data folder itself, so it must not be
        /// passed through Path.GetDirectoryName - that strips its last segment (~/.local/share would
        /// become ~/.local). AppContext.BaseDirectory is the executable's folder, which is also what
        /// Assembly.Location resolves to outside of single-file/AOT publishing, where it is empty.
        /// </remarks>
        public static readonly string PersonalPath =
            OperatingSystem.IsWindows() ? AppContext.BaseDirectory :
            OperatingSystem.IsAndroid() ? Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.Personal)) + Path.DirectorySeparatorChar + "NotesAvalonia" + Path.DirectorySeparatorChar :
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + "NotesAvalonia" + Path.DirectorySeparatorChar;
        static readonly string logFilePath = PersonalPath + "log.txt";

        /// <summary>
        /// Optional hook that receives every log line that passes the configured level. The Android
        /// app mirrors it to logcat, so `adb logcat` shows the same trace as the log file (which is
        /// only reachable through the in-app "Show Logs" view on a release build).
        /// </summary>
        public static Action<string, LogLevel>? OnLog;

        // One line static constructor
        static Logger() => ConfigureLogger();

        /// <summary>
        /// Write logs
        /// </summary>
        public static void WriteLine(object o, LogLevel level = LogLevel.Info)
        {
            try
            {
                // Get logger of calling type (this is horrible for performance but the code looks better this way)
                StackTrace st = new(true);
                var loggerType = st.GetFrames().ElementAt(1).GetMethod()?.DeclaringType;
                if (loggerType == null)
                    loggerType = typeof(Logger);
                var logger = LogManager.GetLogger(loggerType);

                var log4netLevel = level switch
                {
                    LogLevel.Debug => log4net.Core.Level.Debug,
                    LogLevel.Info => log4net.Core.Level.Info,
                    LogLevel.Warn => log4net.Core.Level.Warn,
                    LogLevel.Error => log4net.Core.Level.Error,
                    LogLevel.Fatal => log4net.Core.Level.Fatal,
                    _ => log4net.Core.Level.Info,
                };

                if (level == LogLevel.Debug)
                    logger.Debug(o);
                else if (level == LogLevel.Info)
                    logger.Info(o);
                else if (level == LogLevel.Warn)
                    logger.Warn(o);
                else if (level == LogLevel.Error)
                    logger.Error(o);
                else if (level == LogLevel.Fatal)
                    logger.Fatal(o);

                if (logger.Logger.IsEnabledFor(log4netLevel))
                {
                    try { OnLog?.Invoke(o?.ToString() ?? "", level); } catch { }
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"Logger failed: {e}");
                Debug.WriteLine($"Logger failed: {e}");
            }
        }

        /// <summary>
        /// Override default configuration
        /// </summary>
        public static void ConfigureLogger(bool logToConsole = true, bool logToDebug = true, bool logToFile = true)
        {
            // Set log level based on run configuration
#if DEBUG
            var levelValue = @"<level value=""ALL"" />";
#else
            var levelValue = @"<level value=""INFO"" />";
#endif

            // Add used loggers
            var rootBody = (logToConsole ? @"<appender-ref ref=""ConsoleAppender"" />" : "") +
                           (logToDebug ? @"<appender-ref ref=""DebugAppender"" />" : "") +
                           (logToFile ? @"<appender-ref ref=""FileAppender"" />" : "");
            var body =
                (logToConsole ? @"
                <appender name=""ConsoleAppender"" type=""log4net.Appender.ConsoleAppender"">
                    <layout type=""log4net.Layout.PatternLayout"">
                        <conversionPattern value=""%date [%thread] %-5level %logger [%property{{NDC}}] - %message%newline"" />
                    </layout>
                </appender>" : "") +
                (logToDebug ? @"
                <appender name=""DebugAppender"" type=""log4net.Appender.DebugAppender"">
                    <layout type=""log4net.Layout.PatternLayout"">
                        <conversionPattern value=""%date [%thread] %-5level %logger [%property{{NDC}}] - %message%newline"" />
                    </layout>
                </appender>" : "") +
                (logToFile ? $@"
                <appender name=""FileAppender"" type=""log4net.Appender.RollingFileAppender"">
                    <file value=""{logFilePath}"" />
                    <lockingModel type=""log4net.Appender.FileAppender+MinimalLock"" />
                    <appendToFile value=""true"" />
                    <rollingStyle value=""Size"" />
                    <maxSizeRollBackups value=""2"" />
                    <maximumFileSize value=""500KB"" />
                    <staticLogFileName value=""true"" />
                    <layout type=""log4net.Layout.PatternLayout"">
                        <conversionPattern value=""%date [%thread] %-5level %logger [%property{{NDC}}] - %message%newline"" />
                    </layout>
                </appender>" : "");

            // Combine
            var config = $@"
                <log4net>
                    <root>
                        {levelValue}
                        {rootBody}
                    </root>
                    {body}
                </log4net>";

            // Apply using string stream
            using var stringStream = new MemoryStream(Encoding.UTF8.GetBytes(config));
            XmlConfigurator.Configure(stringStream);
        }
    }
}
