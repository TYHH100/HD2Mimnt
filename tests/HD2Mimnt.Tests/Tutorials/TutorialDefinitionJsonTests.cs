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
    public void Serialize_RoundTripsFreeCardPosition()
    {
        var definition = new TutorialDefinition
        {
            Id = "free-card",
            Steps =
            [
                new TutorialStepDefinition
                {
                    Id = "step-free",
                    Title = "自由卡片",
                    Body = "拖动到任意位置。",
                    Target = new TutorialTarget { AnchorKey = "name:TourTarget" },
                    CardPlacement = TutorialCardPlacement.Free,
                    CardPosition = new TutorialCardPosition { X = 1.4, Y = 0.3 }
                }
            ]
        }.Normalize();

        // 归一化把越界坐标收回 0~1，导出文件里的位置才能在其他分辨率下复用。
        Assert.Equal(1.0, definition.Steps[0].CardPosition!.X, 3);

        var json = TutorialDefinitionJson.Serialize(definition);
        Assert.Contains("\"cardPosition\"", json);
        Assert.Contains("\"free\"", json);

        var restored = TutorialDefinitionJson.Deserialize(json).Steps[0];
        Assert.Equal(TutorialCardPlacement.Free, restored.CardPlacement);
        Assert.Equal(1.0, restored.CardPosition!.X, 3);
        Assert.Equal(0.3, restored.CardPosition.Y, 3);
    }

    [Fact]
    public void Normalize_KeepsCardPositionForOtherPlacements()
    {
        // 非自由模式保留上次拖过的位置：切回「自由」不必重新拖一次。
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "普通方位",
                    Body = "仍带位置记忆。",
                    Target = new TutorialTarget { AnchorKey = "name:A" },
                    CardPlacement = TutorialCardPlacement.Right,
                    CardPosition = new TutorialCardPosition { X = 0.2, Y = 0.8 }
                }
            ]
        }.Normalize();

        Assert.Equal(0.2, definition.Steps[0].CardPosition!.X, 3);
        Assert.Equal(0.8, definition.Steps[0].CardPosition.Y, 3);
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
    public void Normalize_NoTargetStep_ClearsTargetStateButKeepsCopy()
    {
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "开场介绍",
                    Body = "欢迎使用模组库。",
                    Target = new TutorialTarget
                    {
                        Kind = TutorialTargetKind.None,
                        Region = new TutorialRegion { X = 0.1, Y = 0.1, Width = 0.2, Height = 0.2 }
                    },
                    AdvanceOnTargetClick = true,
                    // 拾取时顺带记录的页号：无目标后不该再驱动预览切页。
                    PageIndex = 3
                }
            ]
        }.Normalize();

        var step = definition.Steps[0];
        Assert.Equal(TutorialTargetKind.None, step.Target.Kind);
        Assert.Null(step.Target.Region);
        Assert.False(step.AdvanceOnTargetClick);
        Assert.Null(step.PageIndex);
        Assert.Equal("开场介绍", step.Title);
    }

    [Fact]
    public void NoTargetStep_RoundTripsWithoutLocatorAndValidates()
    {
        var json = TutorialDefinitionJson.Serialize(new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "开场介绍",
                    Body = "这一节先说明整体流程。",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None }
                }
            ]
        }.Normalize());

        Assert.Contains("\"none\"", json, StringComparison.Ordinal);

        var restored = TutorialDefinitionJson.Deserialize(json);
        Assert.Equal(TutorialTargetKind.None, restored.Steps[0].Target.Kind);
        // 无目标步骤不需要锚点或区域，校验不应再报“未选目标”。
        Assert.True(TutorialDefinitionJson.Validate(restored).IsValid);
    }

    [Fact]
    public void Demo_RoundTripsPayloadAndSurvivesNormalize()
    {
        using var payload = System.Text.Json.JsonDocument.Parse(
            """{ "name": "示例模组", "author": "示例作者", "tags": ["Armor"] }""");
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "虚拟详情",
                    Body = "看这个详情面板。",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                    Demo = new TutorialDemo
                    {
                        Kind = TutorialDemoKind.ModDetail,
                        Data = payload.RootElement.Clone()
                    }
                }
            ]
        }.Normalize();

        var json = TutorialDefinitionJson.Serialize(definition);
        Assert.Contains("\"modDetail\"", json, StringComparison.Ordinal);

        var restored = TutorialDefinitionJson.Deserialize(json);
        var demo = restored.Steps[0].Demo;
        Assert.NotNull(demo);
        Assert.Equal(TutorialDemoKind.ModDetail, demo!.Kind);
        Assert.Equal("示例模组", demo.Data!.Value.GetProperty("name").GetString());
        Assert.True(TutorialDefinitionJson.Validate(restored).IsValid);
    }

    [Fact]
    public void Normalize_DropsInactiveDemoAndPageIndexForTargetlessSteps()
    {
        using var payload = System.Text.Json.JsonDocument.Parse("""{ "name": "A" }""");
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                    PageIndex = 3,
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.None, Data = payload.RootElement.Clone() }
                },
                new TutorialStepDefinition
                {
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                    PageIndex = 1,
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.ModDetail, Data = payload.RootElement.Clone() }
                }
            ]
        }.Normalize();

        Assert.Null(definition.Steps[0].Demo);
        Assert.Null(definition.Steps[0].PageIndex);
        // 演示场景自己负责切页，配置里不再保留会与场景冲突的页号。
        Assert.Null(definition.Steps[1].PageIndex);
        Assert.Equal(TutorialDemoKind.ModDetail, definition.Steps[1].Demo!.Kind);
    }

    [Fact]
    public void Validate_ReportsMissingAndInvalidDemoData()
    {
        using var arrayPayload = System.Text.Json.JsonDocument.Parse("[1, 2]");
        var result = TutorialDefinitionJson.Validate(new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "缺数据",
                    Body = "说明",
                    Target = new TutorialTarget { AnchorKey = "name:A" },
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.ModDetail }
                },
                new TutorialStepDefinition
                {
                    Title = "数据不是对象",
                    Body = "说明",
                    Target = new TutorialTarget { AnchorKey = "name:B" },
                    Demo = new TutorialDemo
                    {
                        Kind = TutorialDemoKind.ModDetail,
                        Data = arrayPayload.RootElement.Clone()
                    }
                }
            ]
        });

        Assert.Contains(result.Issues, issue =>
            issue.Code == TutorialValidationCode.MissingDemoData && issue.StepIndex == 0);
        Assert.Contains(result.Issues, issue =>
            issue.Code == TutorialValidationCode.InvalidDemoData && issue.StepIndex == 1);
    }

    [Fact]
    public void Validate_ListedModSceneWithoutData_IsValid()
    {
        // 入列场景缺省用内置示例：作者只勾场景、不准备 JSON 也要能保存。
        var result = TutorialDefinitionJson.Validate(new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "虚拟模组入列",
                    Body = "列表里多了一条模组。",
                    Target = new TutorialTarget { AnchorKey = "name:ModItemsControl" },
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.ModListed }
                }
            ]
        });

        Assert.True(result.IsValid);

        using var arrayPayload = System.Text.Json.JsonDocument.Parse("[1]");
        var invalid = TutorialDefinitionJson.Validate(new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "数据不是对象",
                    Body = "说明",
                    Target = new TutorialTarget { AnchorKey = "name:A" },
                    Demo = new TutorialDemo { Kind = TutorialDemoKind.ModListed, Data = arrayPayload.RootElement.Clone() }
                }
            ]
        });

        // 留空合法，但填了非对象仍要报出来，避免静默忽略。
        Assert.Contains(invalid.Issues, issue => issue.Code == TutorialValidationCode.InvalidDemoData);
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

    [Fact]
    public void Actions_RoundTripAndKeepDragDestination()
    {
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "拖动排序",
                    Body = "按住这一行往上拖。",
                    Target = new TutorialTarget { AnchorKey = "name:ModsList" },
                    ActionLoop = true,
                    Actions =
                    [
                        new TutorialAction
                        {
                            Kind = TutorialActionKind.Drag,
                            ToTarget = new TutorialTarget { AnchorKey = "path:name:ModsList/ListBoxItem#0" },
                            DurationMs = 1800
                        },
                        new TutorialAction { Kind = TutorialActionKind.Wait, DurationMs = 300 }
                    ]
                }
            ]
        }.Normalize();

        var json = TutorialDefinitionJson.Serialize(definition);
        Assert.Contains("\"drag\"", json, StringComparison.Ordinal);
        Assert.Contains("\"actionLoop\": true", json, StringComparison.Ordinal);

        var restored = TutorialDefinitionJson.Deserialize(json).Steps[0];
        Assert.True(restored.ActionLoop);
        Assert.Equal(2, restored.Actions.Count);
        Assert.Equal(TutorialActionKind.Drag, restored.Actions[0].Kind);
        Assert.Equal("path:name:ModsList/ListBoxItem#0", restored.Actions[0].ToTarget!.AnchorKey);
        // 起点留空表示沿用步骤目标，导出后仍为空，由预览层回退。
        Assert.Null(restored.Actions[0].Target);
        Assert.Equal(1800, restored.Actions[0].DurationMs);
        Assert.Equal(TutorialActionKind.Wait, restored.Actions[1].Kind);
    }

    [Fact]
    public void Normalize_ClampsActionDurationAndDropsDestinationOnNonDrag()
    {
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "点击",
                    Body = "点一下就好。",
                    Target = new TutorialTarget { AnchorKey = "name:Save" },
                    Actions =
                    [
                        new TutorialAction
                        {
                            Kind = TutorialActionKind.Click,
                            DurationMs = 99999,
                            ToTarget = new TutorialTarget { AnchorKey = "name:Elsewhere" }
                        },
                        new TutorialAction { Kind = TutorialActionKind.Move, DurationMs = 0 }
                    ]
                }
            ]
        }.Normalize();

        var click = definition.Steps[0].Actions[0];
        Assert.Equal(TutorialAction.MaxDurationMs, click.DurationMs);
        // 非拖动动作的终点是切换类型留下的残留，必须清掉，否则导出文件里藏着一个不会被播放的目标。
        Assert.Null(click.ToTarget);
        Assert.Equal(TutorialAction.DefaultDuration(TutorialActionKind.Move), definition.Steps[0].Actions[1].DurationMs);
    }

    [Fact]
    public void Validate_ReportsIncompleteDrag()
    {
        var definition = new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "拖动",
                    Body = "拖动这一行。",
                    Target = new TutorialTarget { AnchorKey = "name:ModsList" },
                    Actions = [new TutorialAction { Kind = TutorialActionKind.Drag }]
                },
                new TutorialStepDefinition
                {
                    Title = "拖动（缺步骤目标）",
                    Body = "没有目标也没有起点。",
                    Target = new TutorialTarget { Kind = TutorialTargetKind.None },
                    Actions = [new TutorialAction { Kind = TutorialActionKind.Drag }]
                }
            ]
        };

        var result = TutorialDefinitionJson.Validate(definition);

        // 第一步虽然没配起点，但可以沿用步骤目标，缺的只是终点。
        Assert.Contains(result.Issues, issue =>
            issue.Code == TutorialValidationCode.IncompleteAction && issue.StepIndex == 0);
        Assert.Contains(result.Issues, issue =>
            issue.Code == TutorialValidationCode.IncompleteAction && issue.StepIndex == 1);
    }

    [Fact]
    public void Validate_DragWithStepTargetAndConfiguredDestination_IsValid()
    {
        var result = TutorialDefinitionJson.Validate(new TutorialDefinition
        {
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "拖动排序",
                    Body = "拖到列表顶部。",
                    Target = new TutorialTarget { AnchorKey = "name:ModsList" },
                    Actions =
                    [
                        new TutorialAction
                        {
                            Kind = TutorialActionKind.Drag,
                            ToTarget = new TutorialTarget { AnchorKey = "name:DropZone" }
                        }
                    ]
                }
            ]
        });

        Assert.True(result.IsValid);
    }
}
