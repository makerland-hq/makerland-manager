using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MakerlandManager.App.Views;

public enum PromptStyle
{
    Plain,
    Primary,
    Danger,
}

/// <param name="Value">What choosing it answers.</param>
public sealed record PromptChoice<T>(string Label, T Value, PromptStyle Style = PromptStyle.Plain);

/// <summary>A small window that asks one question.</summary>
public sealed class Prompt : Window
{
    private Prompt(string title, string heading, string detail, Control? content, Control buttons)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        ShowInTaskbar = false;
        this[!BackgroundProperty] = this.GetResourceObservable("MlSurface").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("MlText").ToBinding();
        this[!FontFamilyProperty] = this.GetResourceObservable("MlSans").ToBinding();
        var panel = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = heading, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap },
            },
        };
        if (content is not null)
        {
            panel.Children.Add(content);
        }

        panel.Children.Add(buttons);
        Content = panel;
    }

    /// <summary>Asks over <paramref name="owner"/>, or on its own without one. Closing it answers <paramref name="cancel"/>.</summary>
    public static async Task<T> AskAsync<T>(Window? owner, string title, string heading, string detail, string cancelLabel, T cancel, IReadOnlyList<PromptChoice<T>> choices, Control? content = null)
    {
        var answer = new TaskCompletionSource<T>();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var prompt = new Prompt(title, heading, detail, content, buttons);
        var dismiss = new Button { Content = cancelLabel, Classes = { "ml", "strong" }, IsCancel = true };
        dismiss.Click += (_, _) => prompt.Close();
        buttons.Children.Add(dismiss);
        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = choice.Label,
                Classes = { "ml", choice.Style == PromptStyle.Plain ? "strong" : "primary" },
                IsDefault = choice.Style == PromptStyle.Primary,
            };
            if (choice.Style == PromptStyle.Danger)
            {
                button.Classes.Add("danger");
            }

            button.Click += (_, _) =>
            {
                answer.TrySetResult(choice.Value);
                prompt.Close();
            };
            buttons.Children.Add(button);
        }

        // With nothing safe to do on Return, Return cancels.
        dismiss.IsDefault = choices.All(c => c.Style != PromptStyle.Primary);
        prompt.Closed += (_, _) => answer.TrySetResult(cancel);
        if (owner is { IsVisible: true })
        {
            prompt.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _ = prompt.ShowDialog(owner);
        }
        else
        {
            prompt.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            prompt.Show();
        }

        return await answer.Task;
    }

    /// <summary>Says something that needs no answer.</summary>
    public static Task TellAsync(Window? owner, string title, string heading, string detail) =>
        AskAsync(owner, title, heading, detail, "OK", false, []);

    /// <summary>Asks whether to quit while jobs run, since quitting stops them. True to quit.</summary>
    public static Task<bool> AskToQuitAsync(int running) => AskAsync(
        null,
        "Quit Makerland Manager?",
        running == 1 ? "1 job is running." : $"{running} jobs are running.",
        "Quitting stops all running jobs. If a deployment is unfinished, you'll need to finish or remove the VM by hand.",
        "Keep running",
        false,
        [new("Stop and quit", true, PromptStyle.Danger)]);
}
