using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The browser sends the checklist it believes a promotion requires. When its copy fell behind
/// <see cref="PromotionApprovalChecklist"/> by one live item, every Paper -> Live approval from
/// the browser was refused as incomplete. The two lists are compared here so that cannot recur
/// unnoticed.
/// </summary>
public sealed class PromotionChecklistBrowserParityTests
{
    [Theory]
    [InlineData("paperPromotionApprovalChecklist", RunType.Paper)]
    [InlineData("livePromotionApprovalChecklist", RunType.Live)]
    public void BrowserChecklist_NamesExactlyTheItemsTheServerRequires(string declaration, RunType target)
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "Meridian.Ui", "dashboard", "src", "screens", "trading-screen.promotion-evidence.ts"));
        var paper = ReadArray(source, "paperPromotionApprovalChecklist");
        var browser = declaration == "paperPromotionApprovalChecklist"
            ? paper
            : [.. paper, .. ReadArray(source, declaration)];

        browser.Should().BeEquivalentTo(PromotionApprovalChecklist.CreateRequiredFor(target));
    }

    private static string[] ReadArray(string source, string declaration)
    {
        var match = Regex.Match(
            source,
            $@"export const {Regex.Escape(declaration)}: string\[\] = \[(?<body>.*?)\];",
            RegexOptions.Singleline);
        match.Success.Should().BeTrue($"{declaration} is declared as a string array in the promotion evidence module");
        return Regex.Matches(match.Groups["body"].Value, "\"(?<item>[A-Z0-9_]+)\"")
            .Select(static item => item.Groups["item"].Value)
            .ToArray();
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        root.Should().NotBeNull("the browser source belongs to this repository");
        return root!.FullName;
    }
}
