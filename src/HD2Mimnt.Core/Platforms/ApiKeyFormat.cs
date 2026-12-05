namespace HD2Mimnt.Core.Platforms;

/// <summary>个人 API Key 的通用格式校验；密钥是否有效由各平台接口判定。</summary>
public static class ApiKeyFormat
{
    /// <summary>拒绝空值和控制字符并去除首尾空白；不合法时抛出 <see cref="ArgumentException"/>。</summary>
    public static string Validate(string value)
    {
        if (value.Any(char.IsControl) || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("请输入有效的 API 密钥，不能包含换行或控制字符。");
        return value.Trim();
    }
}
