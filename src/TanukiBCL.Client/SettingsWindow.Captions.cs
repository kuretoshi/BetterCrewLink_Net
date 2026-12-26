using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TanukiBCL.VoiceProbe;

namespace TanukiBCL.Client;

public partial class SettingsWindow
{
    private CaptionOptions captionDraft = new();

    private void InitializeCaptions(ObsCaptions? source)
    {
        captionDraft = settings.ObsCaption;
        if (source is null) return;
        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 10) };
        ObsCaptionPanel.Content = panel;
        var english = settings.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        string Label(string ja, string en) => english ? en : ja;
        TextBlock Heading(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) };
        panel.Children.Add(Heading(Label("OBS 字幕", "OBS captions")));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void UpdateStatus()
        {
            status.Text = !LocalStoneSpeech.ModelAvailable ? Label("共有モデルは未インストールです", "Shared model is not installed")
                : !LocalStoneSpeech.RuntimeInstalled ? Label("共有モデルはインストール済みです。VC++ ランタイムが必要です", "Shared model installed. VC++ runtime required")
                : Label("共有モデルはインストール済みです", "Shared model is installed");
        }
        UpdateStatus();
        panel.Children.Add(status);
        var refresh = new Button { Content = Label("再確認", "Check again"), HorizontalAlignment = HorizontalAlignment.Right };
        refresh.Click += (_, _) => { LocalStoneSpeech.RefreshStatus(); UpdateStatus(); };
        panel.Children.Add(refresh);
        var url = new TextBox { IsReadOnly = true, Text = source.Url };
        void Save(CaptionOptions next)
        {
            if (!settingsReady) return;
            captionDraft = next;
            if (next.Enabled)
            {
                var address = source.Reserve(next.Source);
                if (address.Length != 0) captionDraft = next with { Source = address };
            }
            if (!ApplyControls(true, nameof(ClientSettings.ObsCaption))) captionDraft = settings.ObsCaption;
            url.Text = source.Url;
        }
        void Toggle(string text, bool value, Func<bool, CaptionOptions> change)
        {
            var box = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 6, 0, 6) };
            box.Click += (_, _) => { Save(change(box.IsChecked == true)); };
            panel.Children.Add(box);
        }
        void Input(string text, string value, Func<string, CaptionOptions> change, IEnumerable<string>? choices = null)
        {
            panel.Children.Add(Heading(text));
            if (choices is not null)
            {
                var box = new ComboBox { IsEditable = true, IsTextSearchEnabled = true, ItemsSource = choices, Text = value };
                box.SelectionChanged += (_, _) => { if (box.SelectedItem is string selected) Save(change(selected)); };
                box.LostKeyboardFocus += (_, _) => Save(change(box.Text));
                panel.Children.Add(box);
            }
            else
            {
                var box = new TextBox { Text = value };
                box.LostKeyboardFocus += (_, _) => Save(change(box.Text));
                panel.Children.Add(box);
            }
        }
        int Number(string input, int max, int fallback, int min = 0) =>
            int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
            value >= min && value <= max ? value : fallback;

        Toggle(Label("音声を文字起こしする", "Transcribe speech"), captionDraft.Enabled, value => captionDraft with { Enabled = value });
        Toggle(Label("聞こえている参加者の声も字幕にする", "Include audible participants"), captionDraft.Peers, value => captionDraft with { Peers = value });
        panel.Children.Add(Heading(Label("字幕の同時表示人数", "Maximum speakers shown at once")));
        var speakers = new ComboBox { ItemsSource = Enumerable.Range(1, 20), SelectedItem = captionDraft.MaxSpeakers };
        speakers.SelectionChanged += (_, _) => { if (speakers.SelectedItem is int count) Save(captionDraft with { MaxSpeakers = count }); };
        panel.Children.Add(speakers);
        Toggle(Label("字幕にプレイヤー名を表示", "Show player names"), captionDraft.Names, value => captionDraft with { Names = value });
        Toggle(Label("字幕にプレイヤー色を使う", "Use player colors"), captionDraft.PlayerColors, value => captionDraft with { PlayerColors = value });
        Input(Label("字幕の文字色", "Text color"), captionDraft.Color, value => captionDraft with { Color = value }, ["#ffffff", "#000000", "#202020"]);
        Input(Label("字幕のフォント", "Font family"), captionDraft.Font, value => captionDraft with { Font = value },
            Fonts.SystemFontFamilies.Select(family => family.Source).Distinct().Order(StringComparer.CurrentCultureIgnoreCase).Prepend(""));
        Input(Label("文字サイズ（0で自動）", "Font size (0 for auto)"), captionDraft.Size.ToString(), value => captionDraft with { Size = Number(value, 160, captionDraft.Size) });
        Input(Label("縁取りの数", "Outline count"), captionDraft.Outlines.ToString(), value => captionDraft with { Outlines = Number(value, 3, captionDraft.Outlines, 1) }, ["1", "2", "3"]);
        Input(Label("内側の縁取り色", "Inner outline color"), captionDraft.Inner, value => captionDraft with { Inner = value }, ["#ffffff", "#000000"]);
        Input(Label("内側の太さ（px）", "Inner outline width (px)"), captionDraft.InnerWidth.ToString(), value => captionDraft with { InnerWidth = Number(value, 20, captionDraft.InnerWidth) });
        Input(Label("外側の縁取り色", "Outer outline color"), captionDraft.Outer, value => captionDraft with { Outer = value }, ["#ffffff", "#000000"]);
        Input(Label("外側の太さ（px）", "Outer outline width (px)"), captionDraft.OuterWidth.ToString(), value => captionDraft with { OuterWidth = Number(value, 20, captionDraft.OuterWidth) });
        Input(Label("最外側の縁取り色", "Third outline color"), captionDraft.Third, value => captionDraft with { Third = value }, ["#ffffff", "#000000"]);
        Input(Label("最外側の太さ（px）", "Third outline width (px)"), captionDraft.ThirdWidth.ToString(), value => captionDraft with { ThirdWidth = Number(value, 20, captionDraft.ThirdWidth) });
        panel.Children.Add(Heading(Label("OBS 字幕のブラウザソースURL", "OBS caption browser source URL")));
        panel.Children.Add(url);
        var copy = new Button { Content = Label("URLをコピー", "Copy URL"), HorizontalAlignment = HorizontalAlignment.Right };
        copy.Click += (_, _) => { if (url.Text.Length != 0) Clipboard.SetText(url.Text); };
        panel.Children.Add(copy);
    }
}
