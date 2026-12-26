using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.Tests.ViewModels;

public sealed class ModRelationshipsViewModelTests
{
    private static ModRelationship Link(string name, ModRelationshipKind kind = ModRelationshipKind.ResourceReference) =>
        new(Guid.NewGuid(), name, 2,
            [new ModResourceReferenceSample(ResourceReferenceScanner.UnitTypeId, 1, 2, ResourceReferenceKind.Material)], kind);

    [Fact]
    public void Apply_ShouldExposeDependsOnAndDependedBy()
    {
        var vm = new ModRelationshipsViewModel();
        vm.BeginLoad();
        Assert.True(vm.IsActive);
        Assert.True(vm.IsLoading);

        vm.Apply(new ModRelationshipReport
        {
            ModId = Guid.NewGuid(),
            DependsOn = [Link("材质包")],
            DependedBy = [Link("护甲", ModRelationshipKind.SharedRenderConfig)],
            ScannedModCount = 3
        });

        Assert.False(vm.IsLoading);
        Assert.True(vm.HasResult);
        Assert.True(vm.HasDependsOn);
        Assert.True(vm.HasDependedBy);
        Assert.False(vm.IsEmptyStateVisible);
        Assert.Equal(3, vm.ScannedModCount);
        Assert.Equal("材质包", vm.DependsOn[0].TargetModName);
        Assert.False(vm.DependsOn[0].IsTagged);
        Assert.True(vm.DependedBy[0].IsTagged);
        Assert.False(string.IsNullOrWhiteSpace(vm.DependedBy[0].KindText));
        Assert.Contains("2", vm.DependsOn[0].CountText);
        Assert.Single(vm.DependsOn[0].Samples);
    }

    [Fact]
    public void Apply_LoaderChoices_ShouldExposeOptionsAndCountAsContent()
    {
        var vm = new ModRelationshipsViewModel();
        vm.BeginLoad();
        vm.Apply(new ModRelationshipReport
        {
            ModId = Guid.NewGuid(),
            LoaderChoices =
            [
                new ModLoaderChoice([
                    new ModLoaderOption(Guid.NewGuid(), "HD2角色库核心 1.6", "HD2CL"),
                    new ModLoaderOption(Guid.NewGuid(), "IAS 2.2.2 引导包", "IAS")
                ])
            ]
        });

        Assert.True(vm.HasLoaderChoices);
        Assert.True(vm.HasAny);
        Assert.False(vm.IsEmptyStateVisible);
        var choice = Assert.Single(vm.LoaderChoices);
        Assert.Contains("HD2角色库核心 1.6", choice.OptionsText);
        Assert.Contains("IAS 2.2.2 引导包", choice.OptionsText);
        Assert.False(string.IsNullOrWhiteSpace(choice.Hint));
    }

    [Fact]
    public void Apply_EmptyReport_ShouldShowEmptyState()
    {
        var vm = new ModRelationshipsViewModel();
        vm.BeginLoad();
        vm.Apply(new ModRelationshipReport { ModId = Guid.NewGuid(), ScannedModCount = 2 });

        Assert.True(vm.IsEmptyStateVisible);
        Assert.False(vm.HasAny);
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusText));
        Assert.False(vm.IsErrorVisible);
    }

    [Fact]
    public void Fail_ShouldExposeErrorAndResetShouldHideSection()
    {
        var vm = new ModRelationshipsViewModel();
        vm.BeginLoad();
        vm.Fail("目录不可访问");
        Assert.True(vm.IsErrorVisible);
        Assert.False(vm.IsLoading);
        Assert.Contains("目录不可访问", vm.ErrorMessage);
        Assert.False(vm.IsEmptyStateVisible);

        vm.Reset();
        Assert.False(vm.IsActive);
        Assert.False(vm.IsErrorVisible);
        Assert.Empty(vm.DependsOn);
    }
}
