namespace HD2Mimnt.Core.Hd2IAS;

/// <summary>HD2IAS 源模组标记：导入识别到 HD2IndependentRig 配套时自动写入，库页与配置页显示 IAS 徽标。</summary>
public static class Hd2IasSourceTag
{
    public const string Value = "HD2IAS";
}

/// <summary>IAS 2.0 成品标记：转换出的普通模型模组自动写入，用来和源模组及普通模组区分。</summary>
public static class Ias2ProductTag
{
    public const string Value = "IAS2";
}

/// <summary>角色库成品标记：模组库与配置页据此显示 HD2CL 徽标，与 HD2IAS 源模组区分。</summary>
public static class Hd2ClProductTag
{
    public const string Value = "HD2CL";
}
