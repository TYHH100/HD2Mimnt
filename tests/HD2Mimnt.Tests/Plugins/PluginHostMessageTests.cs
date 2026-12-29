using System.Text.Json;
using HD2Mimnt.Core.IPC;
using Xunit;

namespace HD2Mimnt.Tests.Plugins;

/// <summary>
/// 主程序与插件宿主共享 Core 中的同一份消息定义；这里验证按 Type 分发的双向解析对所有消息类型完整、无遗漏。
/// </summary>
public class PluginHostMessageTests
{
    public static IEnumerable<object[]> Messages()
    {
        yield return new object[]
        {
            new LoadPluginCommand
            {
                PluginId = "com.example.sample",
                PluginPath = @"C:\plugins\sample\sample.dll",
                ManifestPath = @"C:\plugins\sample\manifest.json",
                Arguments = new Dictionary<string, string> { ["mode"] = "auto" },
                PermissionMode = "LimitedAccess",
                GrantedPermissions = ["storage.read", "mods.read"],
            },
            false,
        };

        yield return new object[]
        {
            new ExecutePluginCommand
            {
                PluginId = "com.example.sample",
                MethodName = "greet",
                ArgumentsJson = "{\"name\":\"hell-diver\"}",
            },
            false,
        };

        yield return new object[]
        {
            new PluginCompletedResponse
            {
                PluginId = "com.example.sample",
                Success = true,
                ResultJson = "已完成",
                UiJson = "{\"op\":\"replace\",\"blockId\":\"summary\"}",
                DataJson = "{\"count\":3}",
                Errors = ["第一条", "第二条"],
            },
            true,
        };

        yield return new object[]
        {
            new PluginErrorResponse
            {
                PluginId = "com.example.sample",
                ErrorMessage = "boom",
                StackTrace = "   at Sample.Run()",
            },
            true,
        };

        yield return new object[]
        {
            new PluginLogMessage
            {
                PluginId = "com.example.sample",
                Level = "Warning",
                Message = "something odd",
                Exception = "System.InvalidOperationException: odd",
            },
            true,
        };

        yield return new object[]
        {
            new PluginAiRequest
            {
                PluginId = "com.example.sample",
                RequestId = Guid.NewGuid().ToString("N"),
                Prompt = "summarize",
                SystemPrompt = "be brief",
                MaxOutputTokens = 256,
            },
            true,
        };

        yield return new object[]
        {
            new PluginAiResponse
            {
                PluginId = "com.example.sample",
                RequestId = Guid.NewGuid().ToString("N"),
                Success = true,
                Content = "result",
                Error = null,
                TokensUsed = 42,
            },
            false,
        };

        yield return new object[]
        {
            new PluginDataRequest
            {
                PluginId = "com.example.sample",
                RequestId = Guid.NewGuid().ToString("N"),
                Capability = PluginDataCapabilities.Mods,
                Operation = PluginDataOperations.GetMod,
                PayloadJson = "{\"id\":\"11111111-1111-1111-1111-111111111111\"}",
            },
            true,
        };

        yield return new object[]
        {
            new PluginDataResponse
            {
                PluginId = "com.example.sample",
                RequestId = Guid.NewGuid().ToString("N"),
                Success = true,
                ResultJson = "{\"name\":\"示例模组\"}",
                Error = null,
            },
            false,
        };

        yield return new object[]
        {
            new PluginEventMessage
            {
                PluginId = "com.example.sample",
                EventName = "mod.imported",
                PayloadJson = "{\"id\":\"11111111-1111-1111-1111-111111111111\"}",
            },
            false,
        };

        yield return new object[]
        {
            new PluginAuditMessage
            {
                PluginId = "com.example.sample",
                Kind = "storage",
                Action = "writeFile",
                Target = "state.json",
                Detail = "chars=42",
                Success = true,
                Error = null,
            },
            true,
        };
    }

    /// <param name="fromHost">true 表示宿主 → 主程序，false 表示主程序 → 宿主。</param>
    [Theory]
    [MemberData(nameof(Messages))]
    public void Parse_SerializedMessage_RoundTripsEveryField(PluginHostMessage message, bool fromHost)
    {
        var json = JsonSerializer.Serialize(message);

        Assert.Equal(message.GetType().Name, PluginHostMessage.ReadType(json));

        var parsed = fromHost ? PluginHostMessage.ParseFromHost(json) : PluginHostMessage.ParseFromManager(json);

        Assert.NotNull(parsed);
        Assert.Equal(message.GetType(), parsed!.GetType());
        Assert.Equal(json, JsonSerializer.Serialize(parsed));
    }

    [Fact]
    public void Parse_MessageInWrongDirection_ReturnsNull()
    {
        foreach (var row in Messages())
        {
            var json = JsonSerializer.Serialize((PluginHostMessage)row[0]);
            var fromHost = (bool)row[1];

            var wrongDirection = fromHost ? PluginHostMessage.ParseFromManager(json) : PluginHostMessage.ParseFromHost(json);

            Assert.Null(wrongDirection);
        }
    }

    /// <summary>新增消息类型却忘记接入某一方向的解析时，这里立即失败。</summary>
    [Fact]
    public void Parse_EveryMessageKind_IsHandledInExactlyOneDirection_True()
    {
        var kinds = typeof(PluginHostMessage).Assembly
            .GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && type.IsSubclassOf(typeof(PluginHostMessage)))
            .ToList();

        Assert.Equal(12, kinds.Count);

        foreach (var kind in kinds)
        {
            var instance = (PluginHostMessage)Activator.CreateInstance(kind)!;
            var json = JsonSerializer.Serialize(instance);

            Assert.Equal(kind.Name, instance.Type);
            Assert.Equal(kind.Name, PluginHostMessage.ReadType(json));
            Assert.NotNull(PluginHostMessage.ParseFromHost(json) ?? PluginHostMessage.ParseFromManager(json));
            Assert.True((PluginHostMessage.ParseFromHost(json) is null) ^ (PluginHostMessage.ParseFromManager(json) is null),
                $"{kind.Name} 必须恰好被一个方向的解析处理");
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"PluginId\":\"com.example.sample\"}")]
    [InlineData("{\"Type\":\"\"}")]
    [InlineData("{\"Type\":123}")]
    [InlineData("{\"Type\":\"PluginProgressResponse\"}")]
    [InlineData("{\"Type\":\"PluginCompletedResponse\",\"Success\":\"not-a-bool\"}")]
    public void Parse_MalformedOrUnknownJson_ReturnsNull(string json)
    {
        Assert.Null(PluginHostMessage.ParseFromHost(json));
        Assert.Null(PluginHostMessage.ParseFromManager(json));
    }
}
