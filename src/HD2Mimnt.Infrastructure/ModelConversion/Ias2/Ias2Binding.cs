namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 判断部件的物理/姿态资源是否真的驱动了 rigbin 里的骨。
/// 上游 convert.make_binding 用它决定该部件要不要进重定向编译。
/// 解析直接复用 <see cref="Ias2Physics"/> 与 <see cref="Ias2PoseRules"/>，
/// 避免再维护一份容易写错偏移的表头读取。
/// </summary>
public static class Ias2Binding
{
    /// <summary>任一非根物理关节落在模型骨表上就算需要重定向。</summary>
    public static bool PhysicsDrivesBones(byte[] blob, IReadOnlySet<string> bones)
        => Ias2Physics.Parse(blob).Joints.Any(joint => joint.LocalIndex > 0 && bones.Contains(joint.Bone));

    /// <summary>
    /// 衣物姿态规则的目标骨落在模型骨表上就算需要重定向。姿态文件按自己的 unit 取骨表，
    /// 再与模型部件的骨名求交集——目标骨全属于别的骨架的规则对当前部件没有意义。
    /// </summary>
    public static bool PoseDrivesBones(byte[] blob, IReadOnlyDictionary<string, IReadOnlyList<Ias2RigRow>> rigs,
        IReadOnlySet<string> bones)
        => Ias2PoseRules.Read(blob, rigs).Keys.Any(bones.Contains);
}
