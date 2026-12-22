using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TanukiBCL.VoiceProbe;

namespace TanukiBCL.Client;

public sealed class VoiceStoneDictionaryWindow : Window
{
    private VoiceStoneDictionaryData? dictionary;
    private readonly TextBox word = new() { MaxLength = 24, Margin = new(0, 4, 0, 12) };
    private readonly TextBox readings = new() { AcceptsReturn = true, MinHeight = 64, MaxHeight = 100, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 12) };
    private readonly StackPanel rows = new();
    private readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 10) };
    private readonly TextBlock count = new() { Margin = new(0, 4, 0, 8) };
    private readonly Button register = new() { Content = "登録", Margin = new(0, 0, 8, 0), Padding = new(16, 6, 16, 6) };
    private readonly Button cancel = new() { Content = "編集を取り消す", Margin = new(0, 0, 8, 0), Padding = new(12, 6, 12, 6), Visibility = Visibility.Collapsed };
    private string? editing;
    private bool editable;
    private readonly System.Windows.Threading.DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Func<TanukiBCL.VoiceProbe.GameMemory.AmongUsState?> context;

    public VoiceStoneDictionaryWindow(Func<TanukiBCL.VoiceProbe.GameMemory.AmongUsState?> context)
    {
        this.context = context;
        Title = "音声認識の登録辞書"; Width = 640; Height = 720; MinWidth = 460; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(34, 30, 40)); Foreground = Brushes.White; FontSize = 14;
        foreach (var input in new[] { word, readings })
        { input.Background = new SolidColorBrush(Color.FromRgb(47, 41, 55)); input.Foreground = Brushes.White; input.BorderBrush = Brushes.Gray; input.Padding = new(8); }
        var panel = new StackPanel { Margin = new(20) };
        panel.Children.Add(new TextBlock { Text = Title, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 12) });
        panel.Children.Add(Description("登録した単語名と読み方を、変身・NGワード・音声認証・ボイスストーンの判定に共通で使用します。ボイスストーンは文章を補正した後、先頭から部屋の設定文字数分を採用します。"));
        panel.Children.Add(Description("単語名（1〜12文字、空白・記号は不可）")); panel.Children.Add(word);
        panel.Children.Add(Description("読み方（任意。改行で区切って3件まで）")); panel.Children.Add(readings);
        AutomationProperties.SetName(word, "単語名"); AutomationProperties.SetName(readings, "読み方");
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(register); actions.Children.Add(cancel);
        var reload = new Button { Content = "再読み込み", Padding = new(12, 6, 12, 6) }; reload.Click += (_, _) => Load(); actions.Children.Add(reload);
        register.Click += (_, _) => Register(); cancel.Click += (_, _) => Reset();
        panel.Children.Add(actions); panel.Children.Add(notice); panel.Children.Add(count);
        panel.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        panel.Children.Add(Description("ホストが登録した辞書を部屋全員で共有します。参加者は閲覧のみできます。登録しても音声認識の全文自体は変わりません。"));
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        refresh.Tick += (_, _) => { if (!editable || editing == null && word.Text.Length == 0 && readings.Text.Length == 0) Load(); };
        Loaded += (_, _) => { Load(); refresh.Start(); };
        Closed += (_, _) => refresh.Stop();
    }
    private static TextBlock Description(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 6), Foreground = new SolidColorBrush(Color.FromRgb(194, 185, 201)) };
    private void Load()
    {
        try { var view = VoiceStoneDictionaryAccess.Read(context()); dictionary = view.Dictionary; editable = view.Editable; Reset(); notice.Text = view.Message; Render(); }
        catch { dictionary = null; register.IsEnabled = false; notice.Text = "登録辞書を読み込めませんでした。内容を確認して再読み込みしてください。"; }
    }
    private void Reset() { editing = null; word.Text = ""; readings.Text = ""; register.Content = "登録"; cancel.Visibility = Visibility.Collapsed; }
    private void Register()
    {
        if (dictionary is null || !editable) return;
        var entry = new VoiceStoneDictionaryEntry(word.Text, readings.Text.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray());
        var next = editing is null ? dictionary.Entries.Append(entry).ToArray()
            : dictionary.Entries.Select(old => old.Word == editing ? entry : old).ToArray();
        Save(next);
    }
    private void Save(VoiceStoneDictionaryEntry[] entries)
    {
        try { dictionary = VoiceStoneDictionaryAccess.Save(context(), new(1, entries)); Reset(); notice.Text = "保存しました。ホストから同期された後の音声認識で使用します。"; Render(); }
        catch (Exception ex) { notice.Text = ex.Message; }
    }
    private void Render()
    {
        rows.Children.Clear(); register.IsEnabled = dictionary != null && editable; word.IsEnabled = readings.IsEnabled = register.IsEnabled;
        count.Text = $"{dictionary?.Entries.Length ?? 0} / 100語";
        foreach (var entry in dictionary?.Entries ?? [])
        {
            var row = new DockPanel { Margin = new(0, 3, 0, 7), LastChildFill = true };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var edit = new Button { Content = "編集", Padding = new(10, 4, 10, 4), Margin = new(8, 0, 6, 0) };
            edit.IsEnabled = editable;
            edit.Click += (_, _) => { editing = entry.Word; word.Text = entry.Word; readings.Text = string.Join('\n', entry.Readings); register.Content = "変更を保存"; cancel.Visibility = Visibility.Visible; word.Focus(); };
            var remove = new Button { Content = "削除", Padding = new(10, 4, 10, 4) };
            remove.IsEnabled = editable;
            remove.Click += (_, _) => { if (dictionary != null) Save(dictionary.Entries.Where(e => e.Word != entry.Word).ToArray()); };
            actions.Children.Add(edit); actions.Children.Add(remove); DockPanel.SetDock(actions, Dock.Right); row.Children.Add(actions);
            row.Children.Add(new TextBlock { Text = entry.Word + (entry.Readings.Length > 0 ? "\n" + string.Join("、", entry.Readings) : ""), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            rows.Children.Add(row);
        }
    }
}
