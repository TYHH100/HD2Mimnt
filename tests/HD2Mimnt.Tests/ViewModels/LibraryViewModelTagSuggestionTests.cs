using System.Reflection;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.ViewModels;
using Moq;

namespace HD2Mimnt.Tests.ViewModels;

public sealed class LibraryViewModelTagSuggestionTests
{
    /// <summary>
    /// 自动防抖搜索与手动执行搜索都会刷新列表，但不得关闭正在输入的 @ 标签补全弹层；
    /// 弹层只随搜索文本内容（UpdateTagSuggestions）或选择标签/Esc 关闭。
    /// </summary>
    [Fact]
    public async Task ExecuteSearch_ShouldKeepTagSuggestionPopupOpen()
    {
        var repo = new Mock<IModRepository>();
        repo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Mod>());
        var vm = new LibraryViewModel(null!, new SearchService(repo.Object), null!, null!, null!, null!, null!);
        var mod = new ModItemViewModel(new Mod
        {
            Id = Guid.NewGuid(),
            Name = "Example",
            Path = "example",
            Tags = ["标签A"]
        });
        typeof(LibraryViewModel)
            .GetField("_allMods", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new List<ModItemViewModel> { mod });

        vm.SearchText = "@标";
        Assert.True(vm.IsTagSuggestionOpen);
        Assert.Contains("标签A", vm.TagSuggestions);

        await vm.ExecuteSearchCommand.ExecuteAsync(null);

        Assert.True(vm.IsTagSuggestionOpen);
        Assert.Contains("标签A", vm.TagSuggestions);
    }
}
