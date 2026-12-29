using HD2Mimnt.Application.Services;
using Xunit;

namespace HD2Mimnt.Tests.Services;

public class PluginAuditRedactorTests
{
    private readonly PluginAuditRedactor _redactor = new(new PluginSecretGuard());

    [Fact]
    public void RedactJson_SensitiveKeys_AreMaskedAndFlagged()
    {
        var json = "{\"apiKey\":\"demoKeyValue\",\"password\":\"demoPassValue\",\"modName\":\"示例模组\",\"nested\":{\"token\":\"demoTokenValue\"}}";

        var result = _redactor.RedactJson(json, out var changed);

        Assert.True(changed);
        Assert.NotNull(result);
        Assert.DoesNotContain("demoKeyValue", result);
        Assert.DoesNotContain("demoPassValue", result);
        Assert.DoesNotContain("demoTokenValue", result);
        Assert.Contains("示例模组", result);
        Assert.Contains("***", result);
    }

    [Fact]
    public void RedactJson_NormalJson_IsUnchanged()
    {
        var json = "{\"command\":\"greet\",\"count\":3,\"ok\":true}";

        var result = _redactor.RedactJson(json, out var changed);

        Assert.False(changed);
        Assert.Equal(json, result);
    }

    [Fact]
    public void RedactText_SensitiveAssignment_IsMasked()
    {
        var text = "request password=demoPass token: demoToken";

        var result = _redactor.RedactText(text, out var changed);

        Assert.True(changed);
        Assert.DoesNotContain("demoPass", result);
        Assert.DoesNotContain("demoToken", result);
        Assert.Contains("password=***", result);
    }

    [Fact]
    public void RedactText_UserPathEmailAndHighEntropyToken_AreMasked()
    {
        var text = "path=C:\\Users\\demoUser\\Documents\\file.txt mail=demo@example.com token=AbCdEfGhIjKlMnOpQrStUvWx12";

        var result = _redactor.RedactText(text, out var changed);

        Assert.True(changed);
        Assert.DoesNotContain("demoUser", result);
        Assert.DoesNotContain("demo@example.com", result);
        Assert.DoesNotContain("AbCdEfGhIjKlMnOpQrStUvWx12", result);
        Assert.Contains("C:\\Users\\***", result);
    }

    [Fact]
    public void RedactText_TruncatesOverlongText()
    {
        var text = new string('a', 50);

        var result = _redactor.RedactText(text, out var changed, maxLength: 10);

        Assert.True(changed);
        Assert.StartsWith("aaaaaaaaaa", result);
        Assert.EndsWith("…[已截断]", result);
    }

    [Fact]
    public void RedactText_PlainText_IsUnchanged()
    {
        const string text = "执行命令 greet，结果 3 条";

        var result = _redactor.RedactText(text, out var changed);

        Assert.False(changed);
        Assert.Equal(text, result);
    }
}
