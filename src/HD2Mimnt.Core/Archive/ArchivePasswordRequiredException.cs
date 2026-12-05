namespace HD2Mimnt.Core.Archive;

/// <summary>
/// 压缩包已加密、需要密码才能继续解压时抛出。消息键 <c>ArchivePasswords.Required</c>
/// 由上层翻译，调用方据此提示用户输入密码或补充已保存的密码。
/// </summary>
public sealed class ArchivePasswordRequiredException() : IOException("ArchivePasswords.Required");
