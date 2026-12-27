using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.Views;

internal sealed class WorkspaceShellFallbackContent : Border
{
}

internal static class WorkspaceShellFallbackContentFactory
{
    public static FrameworkElement CreateDockFailureContent(string pageTitle, Exception ex)
    {
        var stack = new StackPanel
        {
            Margin = new Thickness(20)
        };

        stack.Children.Add(new TextBlock
        {
            Text = "Workflow unavailable",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushRegistry.PrimaryText
        });

        stack.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            Text = pageTitle,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushRegistry.PrimaryText
        });

        stack.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            Text = ex.Message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = BrushRegistry.MutedText
        });

        stack.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 12, 0, 0),
            Text = "The shell stayed active so you can continue using other workspace tools.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = BrushRegistry.MutedText,
            Opacity = 0.82
        });

        return new WorkspaceShellFallbackContent
        {
            Background = BrushRegistry.CardBackground,
            BorderBrush = BrushRegistry.Error,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Child = stack
        };
    }

    internal static bool IsFallbackContent(object? content) => content is WorkspaceShellFallbackContent;
}
