using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.Tests.Tutorials;

/// <summary>
/// 引导配置的序列化、规范化与校验回归：
/// 这份结构后续要交给插件与正式文案替换，字段丢失或静默降级都会让引导指错位置。
/// </summary>
public sealed class TutorialDefinitionJsonTests
{
    private static TutorialDefinition CreateDefinition()
    {
        var definition = new TutorialDefinition
        {
            Id = "library-tour",
            Title = "模组库入门",
            Description = "导入、启用与部署",
            Steps =
            [
                new TutorialStepDefinition
                {
                    Id = "step-1",
                    Title = "导入模组",
                    Body = "点击工具栏的导入按钮。",
                    Target = new TutorialTarget
                    {
                        Kind = TutorialTargetKind.Anchor,
                        AnchorKey = "name:ImportButton",
                        Candidates = ["name:ImportButton", "anchor:library.import"],
                        DisplayName = "ImportButton",
                        ControlType = "Button"
                    },
                    CardPlacement = TutorialCardPlacement.Right,
                    PageIndex = 1
                },
                new TutorialStepDefinition
                {
                    Id = "step-2",
                    Title = "框选区域",
                    Body = "这里是状态栏。",
                    Target = new TutorialTarget
                    {
                        Kind = TutorialTargetKind.Region,
                        Region = new TutorialRegion { X = 0.1, Y = 0.9, Width = 0.4, Height = 0.08 }
                    },
                    AdvanceOnTargetClick = true
                }
            ]
        };
        return definition.Normalize();
    }

    [Fact]
    public void Serialize_Deserialize_RoundTripsAllFields()
    {
        var original = CreateDefinition();

        var json = TutorialDefinitionJson.Serialize(original);
        var restored = TutorialDefinitionJson.Deserialize(json);

        Assert.Equal(original.Id, restored.Id);
        Assert.Equal(original.Title, restored.Title);
        Assert.Equal(2, restored.Steps.Count);

        var anchor = restored.Steps[0];
        Assert.Equal(TutorialTargetKind.Anchor, anchor.Target.Kind);
        Assert.Equal("name:ImportButton", anchor.Target.AnchorKey);
        Assert.Equal(TutorialCardPlacement.Right, anchor.CardPlacement);
        Assert.Equal(1, anchor.PageIndex);
        Assert.Equal(["name:ImportButton", "anchor:library.import"], anchor.Target.Candidates);

        var region = restored.Steps[1];
        Assert.Equal(TutorialTargetKind.Region, region.Target.Kind);
        Assert.True(region.AdvanceOnTargetClick);
        Assert.Equal(0.1, region.Target.Region!.X, 3);
        Assert.Equal(0.4, region.Target.Region.Width, 3);
    }

    [Fact]
    public void Serialize_KeepsChineseReadable()
    {
        var json = TutorialDefinitionJson.Serialize(CreateDefinition());

        Assert.Contains("模组库入门", json);
        Assert.DoesNotContain("\\u6A21", json);
    }

    [Fact]
    public void Serialize_UsesStableContractNames()
    {
        var json = TutorialDefinitionJson.Serialize(CreateDefinition());

        // 属性 camelCase、枚举按名字：导出文件才能被插件与外部工具稳定解析。
        Assert.Contains("\"anchorKey\"", json);
        Assert.Contains("\"anchor\"", json);
        Assert.DoesNotContain("\"AnchorKey\"", json);
    }

    [Fact]
    public void Deserialize_RejectsNewerSchemaVersion()
    {
        var json = """
        { "schemaVersion": 99, "id": "x", "steps": [] }
        """;

        var error = Assert.Throws<InvalidDataException>(() => TutorialDefinitionJson.Deserialize(json));

        Assert.Contains("99", error.Message);
    }

    [Fact]
    public void Deserialize_InvalidJson_ThrowsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => TutorialDefinitionJson.Deserialize("{ not json"));
        Assert.Throws<InvalidDataException>(() => TutorialDefinitionJson.Deserialize("   "));
    }

    [Fact]
    public void Normalize_ClampsRegionAndClearsUnusedRegion()
    {
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Target = new TutorialTarget
                    {
                        Kind = TutorialTargetKind.Region,
                        Region = new TutorialRegion { X = 0.9, Y = 0.95, Width = 0.5, Height = 0.2 }
                    }
                },
                new TutorialStepDefinition
                {
                    Target = new TutorialTarget
                    {
                        Kind = TutorialTargetKind.Anchor,
                        AnchorKey = "name:A",
                        Region = new TutorialRegion { X = 0.1, Y = 0.1, Width = 0.2, Height = 0.2 }
                    }
                }
            ]
        }.Normalize();

        var region = definition.Steps[0].Target.Region!;
        Assert.True(region.X + region.Width <= 1.0001);
        Assert.True(region.Y + region.Height <= 1.0001);
        Assert.Null(definition.Steps[1].Target.Region);
    }

    [Fact]
    public void Validate_ReportsEveryBlockingIssue()
    {
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition { Title = "", Body = "", Target = new TutorialTarget() },
                new TutorialStepDefinition
                {
                    Id = "same",
                    Title = "有标题",
                    Body = "有说明",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.Region }
                },
                new TutorialStepDefinition
                {
                    Id = "same",
                    Title = "重复标识",
                    Body = "也有说明",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.Anchor, AnchorKey = "name:X" }
                }
            ]
        };

        var result = TutorialDefinitionJson.Validate(definition);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == TutorialValidationCode.EmptyTitle && issue.StepIndex == 0);
        Assert.Contains(result.Issues, issue => issue.Code == TutorialValidationCode.EmptyBody && issue.StepIndex == 0);
        Assert.Contains(result.Issues, issue => issue.Code == TutorialValidationCode.MissingTarget && issue.StepIndex == 0);
        Assert.Contains(result.Issues, issue => issue.Code == TutorialValidationCode.InvalidRegion && issue.StepIndex == 1);
        Assert.Contains(result.Issues, issue => issue.Code == TutorialValidationCode.DuplicateStepId && issue.StepIndex == 2);
    }

    [Fact]
    public void EnumerateAnchorKeys_DeduplicatesAndKeepsPriority()
    {
        var target = new TutorialTarget
        {
            AnchorKey = "name:Primary",
            Candidates = ["name:Secondary", "name:Primary", "anchor:stable"]
        };

        Assert.Equal(["name:Primary", "name:Secondary", "anchor:stable"], target.EnumerateAnchorKeys());
    }

    [Fact]
    public void Split_UsesNamePrefixForPlainKeys()
    {
        Assert.Equal((TutorialAnchorKeys.AnchorPrefix, "a"), TutorialAnchorKeys.Split("anchor:a"));
        Assert.Equal((TutorialAnchorKeys.AutomationPrefix, "b"), TutorialAnchorKeys.Split("automation:b"));
        Assert.Equal((TutorialAnchorKeys.NamePrefix, "c"), TutorialAnchorKeys.Split("name:c"));
        Assert.Equal((TutorialAnchorKeys.NamePrefix, "d"), TutorialAnchorKeys.Split("d"));
    }
}
