using HD2Mimnt.UI.Services;

namespace HD2Mimnt.Tests.Services;

public class MotionEffectsPopScaleTests
{
    [Theory]
    [InlineData(400, 300, 0.92)]            // 小弹窗：缩到下限为止
    [InlineData(1280, 760, 1 - 40.0 / 760)] // 大面板：边缘缩进封顶 40 DIP
    [InlineData(760, 1280, 1 - 40.0 / 760)] // 按短边计算
    [InlineData(0, 0, 0.97)]                // 尚未布局
    [InlineData(-1, 300, 0.97)]
    public void GetPopStartScale_VariousSizes_ClampsInsetAndFloor(double width, double height, double expected)
        => Assert.Equal(expected, MotionEffects.GetPopStartScale(width, height), 9);

    [Fact]
    public void GetPopStartScale_NonFiniteSize_FallsBackToUnmeasuredScale()
    {
        Assert.Equal(0.97, MotionEffects.GetPopStartScale(double.NaN, 300), 9);
        Assert.Equal(0.97, MotionEffects.GetPopStartScale(300, double.PositiveInfinity), 9);
    }
}
