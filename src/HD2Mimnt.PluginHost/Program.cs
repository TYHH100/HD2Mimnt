using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.Platforms;
using HD2Mimnt.PluginHost.IPC;
using HD2Mimnt.PluginSDK;
using System.Text.Json;

namespace HD2Mimnt.PluginHost;

/// <summary>
/// Plugin host process entry point
/// Executes plugins in isolated process
/// </summary>
class Program
{
    static async Task<int> Main(string[] args)
    {
        var pluginId = string.Empty;
        var pipeName = string.Empty;

        // Parse command line arguments
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--plugin-id" && i + 1 < args.Length)
            {
                pluginId = args[i + 1];
            }
            else if (args[i] == "--pipe-name" && i + 1 < args.Length)
            {
                pipeName = args[i + 1];
            }
        }

        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrEmpty(pipeName))
        {
            Console.Error.WriteLine($"Usage: {ExecutablePathResolver.ExecutableName("HD2Mimnt.PluginHost")} --plugin-id <id> --pipe-name <name>");
            return 1;
        }

        // Id 会拼进数据目录路径（Plugins/<id>），非法字符集（路径分隔符/遍历序列）直接拒绝，
        // 不进入任何目录创建与存储初始化
        if (!PluginSDK.PluginId.IsValid(pluginId))
        {
            Console.Error.WriteLine($"Invalid plugin id: {pluginId}");
            return 2;
        }

        PluginHostPipeClient? pipeClient = null;
        IPluginRuntime? runtime = null;

        try
        {
            // Connect to main application via IPC
            pipeClient = new PluginHostPipeClient(pipeName, Environment.GetEnvironmentVariable("HD2MIMNT_IPC_DIR"));
            await pipeClient.ConnectAsync(timeoutMilliseconds: 10000);

            // 第一帧先自报本次启动的握手令牌：主程序据此确认连接来自本次启动的宿主，而不是抢连的其它进程
            var ipcToken = Environment.GetEnvironmentVariable(PluginHello.TokenEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(ipcToken))
            {
                throw new InvalidOperationException("缺少插件宿主握手令牌，拒绝连接主程序");
            }

            await pipeClient.SendMessageAsync(new PluginHello
            {
                Type = nameof(PluginHello),
                PluginId = pluginId,
                Token = ipcToken
            });

            // Create logger first: 运行时加载阶段（含脚本解释）就要能回传日志
            var logger = new PluginHostLogger((level, message, exception) =>
            {
                var logMsg = new PluginLogMessage
                {
                    Type = nameof(PluginLogMessage),
                    PluginId = pluginId,
                    Level = level,
                    Message = message,
                    Exception = exception?.ToString()
                };
                pipeClient.SendMessageAsync(logMsg).Wait();
            });

            // Wait for LoadPlugin command
            var loadCommand = await pipeClient.ReceiveMessageAsync<LoadPluginCommand>();
            if (loadCommand == null)
            {
                throw new InvalidOperationException("Failed to receive LoadPlugin command");
            }

            // 按 manifest 的 kind 选择运行时：程序集插件或 Lua 脚本插件
            runtime = await PluginRuntimeFactory.CreateAsync(pluginId, loadCommand, logger);

            // 权限快照本地判定：FullAccess 全放行，其余按 GrantedPermissions 大小写不敏感匹配
            bool HasPermission(string permission) =>
                string.Equals(loadCommand.PermissionMode, "FullAccess", StringComparison.OrdinalIgnoreCase)
                || loadCommand.GrantedPermissions.Contains(permission, StringComparer.OrdinalIgnoreCase);

            // Create plugin context
            // AI 与只读数据能力共用同一请求通道：管道同一时刻只允许一个读取者
            var requestChannel = new PluginHostRequestChannel(pipeClient);

            // 存储/配置等宿主本地操作上报主程序写审计日志；上报失败不影响操作本身
            async Task ReportAuditAsync(string kind, string action, string? target, string? detail, bool success, string? error)
            {
                try
                {
                    await pipeClient.SendMessageAsync(new PluginAuditMessage
                    {
                        Type = nameof(PluginAuditMessage),
                        PluginId = pluginId,
                        Kind = kind,
                        Action = action,
                        Target = target,
                        Detail = detail,
                        Success = success,
                        Error = error
                    });
                }
                catch
                {
                    // 管道断开时忽略，宿主退出由主程序统一清理
                }
            }

            var auditReporter = new PluginAuditReporter(ReportAuditAsync);
            var storage = new PluginHostStorage(pluginId, HasPermission, auditReporter);
            var dataClient = new PluginHostDataClient(requestChannel, pluginId);
            var modAccess = new PluginHostModAccess(dataClient, HasPermission);
            var deployment = new PluginHostDeploymentAccess(dataClient, HasPermission);
            var archive = new PluginHostArchiveAccess(dataClient, HasPermission);
            var configuration = new PluginHostConfiguration(pluginId, HasPermission, auditReporter);
            var ai = new PluginHostAiClient(requestChannel, pluginId);
            var context = new PluginHostContext(logger, storage, modAccess, configuration, ai, deployment, archive);

            // Initialize plugin
            await runtime.InitializeAsync(context);

            // 声明与实现一致性：manifest 声明但没有实现的命令在这里暴露，不阻断加载
            foreach (var diagnostic in runtime.Diagnostics)
            {
                logger.Warning(diagnostic);
            }

            // Send ready response
            await pipeClient.SendMessageAsync(new PluginCompletedResponse
            {
                Type = nameof(PluginCompletedResponse),
                PluginId = pluginId,
                Success = true,
                ResultJson = "Plugin loaded and initialized"
            });

            // Wait for commands; 协议以 Type 字符串分发，解析逻辑与主程序共享 Core 中的同一定义
            while (pipeClient.IsConnected)
            {
                var json = await pipeClient.ReceiveRawAsync();
                if (json is null) break;

                if (PluginHostMessage.ParseFromManager(json) is ExecutePluginCommand executeCmd)
                {
                    await HandleExecuteCommandAsync(runtime, context, executeCmd, pipeClient, pluginId);

                    // 脚本超时后无法安全中断 Lua 状态机：回执已发出，这里回收整个进程
                    if (runtime.HasRunawayExecution)
                    {
                        logger.Error("检测到失控执行，插件宿主进程即将退出");
                        return 70;
                    }
                }
                else if (PluginHostMessage.ParseFromManager(json) is PluginEventMessage eventMsg)
                {
                    await HandleEventAsync(runtime, context, eventMsg, pipeClient, pluginId);

                    if (runtime.HasRunawayExecution)
                    {
                        logger.Error("事件处理失控，插件宿主进程即将退出");
                        return 70;
                    }
                }
            }

            // Shutdown plugin
            await runtime.ShutdownAsync();

            return 0; // Success
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Plugin host failed: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);

            if (pipeClient != null)
            {
                try
                {
                    await pipeClient.SendMessageAsync(new PluginErrorResponse
                    {
                        Type = nameof(PluginErrorResponse),
                        PluginId = pluginId,
                        ErrorMessage = ex.Message,
                        StackTrace = ex.StackTrace
                    });
                }
                catch
                {
                    // Failed to send error, pipe may be disconnected
                }
            }

            return 1; // Failure
        }
        finally
        {
            runtime?.Dispose();
            pipeClient?.Dispose();
        }
    }

    static async Task HandleExecuteCommandAsync(
        IPluginRuntime runtime,
        PluginHostContext context,
        ExecutePluginCommand command,
        PluginHostPipeClient pipeClient,
        string pluginId)
    {
        try
        {
            if (!runtime.Commands.TryGetValue(command.MethodName, out var handler))
            {
                await pipeClient.SendMessageAsync(new PluginCompletedResponse
                {
                    Type = nameof(PluginCompletedResponse),
                    PluginId = pluginId,
                    Success = false,
                    Errors = new List<string> { $"插件未提供命令 '{command.MethodName}'" }
                });
                return;
            }

            var commandContext = new PluginCommandContext(
                context.Logger,
                context.Storage,
                context.Configuration,
                command.ArgumentsJson,
                context.AI,
                context.ModAccess,
                context.Deployment,
                context.Archive);

            var result = await handler.ExecuteAsync(commandContext, CancellationToken.None);

            await pipeClient.SendMessageAsync(new PluginCompletedResponse
            {
                Type = nameof(PluginCompletedResponse),
                PluginId = pluginId,
                Success = result.Success,
                ResultJson = result.Success ? result.Message : null,
                UiJson = result.Ui is null
                    ? null
                    : JsonSerializer.Serialize(result.Ui, PluginManifestJson.Options),
                DataJson = result.Data is { } data
                    ? JsonSerializer.Serialize(data, PluginManifestJson.Options)
                    : null,
                Errors = result.Success ? null : new List<string> { result.Error ?? "命令执行失败" }
            });
        }
        catch (Exception ex)
        {
            await pipeClient.SendMessageAsync(new PluginErrorResponse
            {
                Type = nameof(PluginErrorResponse),
                PluginId = pluginId,
                ErrorMessage = ex.Message,
                StackTrace = ex.StackTrace
            });
        }
    }

    static async Task HandleEventAsync(
        IPluginRuntime runtime,
        PluginHostContext context,
        PluginEventMessage message,
        PluginHostPipeClient pipeClient,
        string pluginId)
    {
        try
        {
            var result = await runtime.HandleEventAsync(message.EventName, message.PayloadJson, context, CancellationToken.None);

            if (result is null)
            {
                // 插件未实现对应事件处理器：按“已接收、无需处理”回执
                await pipeClient.SendMessageAsync(new PluginCompletedResponse
                {
                    Type = nameof(PluginCompletedResponse),
                    PluginId = pluginId,
                    Success = true
                });
                return;
            }

            var dataJson = result.Data is { } data
                ? JsonSerializer.Serialize(data, PluginDataJson.Options)
                : result is PluginAnalysisResult analysis
                    ? JsonSerializer.Serialize(analysis, PluginDataJson.Options)
                    : null;

            await pipeClient.SendMessageAsync(new PluginCompletedResponse
            {
                Type = nameof(PluginCompletedResponse),
                PluginId = pluginId,
                Success = result.Success,
                ResultJson = result.Success ? result.Message : null,
                DataJson = dataJson,
                Errors = result.Success ? null : new List<string> { result.Error ?? "事件处理失败" }
            });
        }
        catch (Exception ex)
        {
            await pipeClient.SendMessageAsync(new PluginErrorResponse
            {
                Type = nameof(PluginErrorResponse),
                PluginId = pluginId,
                ErrorMessage = ex.Message,
                StackTrace = ex.StackTrace
            });
        }
    }
}
