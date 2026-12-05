namespace HD2Mimnt.Core.Hd2IAS;

/// <summary>
/// HD2IAS 普通 data 模组目录的标识。写入端（Infrastructure）与判定端（Application）共用同一份常量，
/// 避免两侧各留副本后漂移：标识文件缺失即视为手工改动，清单 GUID 用于识别数据目录模组。
/// </summary>
public static class Hd2IASDataDirectory
{
    public const string IdentityFile = "hd2mimnt-hd2ias.json";

    public static readonly Guid ManifestGuid = new("03cb684e-371e-4898-b8dd-499c420c7c73");
}
