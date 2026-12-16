using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private bool PointSelected => _slaveReady && BusRole.SelectedItem == PointRole;
    private static string BookLibrary => LocalFiles.PathFor("pointbooks");
    private readonly List<(PointBook Book, string? File)> _books = [];
    private PointBook? _previewBook;
    private PointBook? CurrentBook => BookList.SelectedIndex is int i && i >= 0 && i < _books.Count ? _books[i].Book : null;
    private PollGroup? SourceGroup => CurrentBook?.Master.Groups.ElementAtOrDefault(BookGroup.SelectedIndex);

    private void ShowBooks(string? select = null)
    {
        select ??= CurrentBook?.Name;
        BookList.ItemsSource = null;
        _books.Clear();
        _books.Add((new("当前主站", Template, []), null));
        _books.Add((new("传感器示例", new(1, [PollGroup.Demo()]), [new(1, 2, 0, [0, 0x41CC, 520, 1200])]), null));
        if (_previewBook != null) _books.Add((_previewBook, null));
        try
        {
            if (Directory.Exists(BookLibrary))
                foreach (var file in Directory.EnumerateFiles(BookLibrary, "*.json").Order())
                    try { _books.Add((PointBook.Load(file), file)); }
                    catch (Exception ex) { Notify("模板加载失败。" + ex.Message); }
        }
        catch (Exception ex) { Notify(ex.Message); }
        BookList.ItemsSource = _books.Select(b => b.Book == _previewBook ? "预览 · " + b.Book.Name : b.Book.Name).ToArray();
        BookList.SelectedIndex = Math.Max(0, _books.FindIndex(b => b.Book.Name == select));
    }

    private void BookChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CurrentBook is not { } book) return;
        RemoveBook.IsEnabled = _books[BookList.SelectedIndex].File != null;
        var groups = book.Master.Groups;
        BookGroup.ItemsSource = groups.Select(g => g.Name).ToArray();
        BookGroup.SelectedIndex = 0;
        BookSummary.Text = $"{groups.Select(g => g.Unit).Distinct().Count()} 站   ·   {groups.Length} 组   ·   {groups.Sum(g => g.Fields.Length)} 个字段   ·   {book.Seeds.Length} 个初值";
        PreviewGroup();
    }

    private void BookGroupChanged(object sender, SelectionChangedEventArgs args) => PreviewGroup();

    private void PreviewGroup()
    {
        if (SourceGroup is not { } group || CurrentBook is not { } book) return;
        BookDetails.Text = group.Description;
        BookFields.ItemsSource = group.Fields.Select(f =>
        {
            int offset = group.Bits ? f.ByteOffset * 8 + f.Bit : f.ByteOffset / 2;
            var seed = book.Seeds.FirstOrDefault(s => s.Unit == group.Unit && s.Area + 1 == group.Function && s.Address == group.Address + offset);
            string value = seed == null ? "" : "    初值 " + string.Join(" ", seed.Values.Select(x => $"0x{x:X4}"));
            return $"{group.DisplayAddress(offset)}    {f.Name}    {f.Format}    × {f.Scale}   {f.Unit}{value}";
        }).ToArray();
    }

    private async void ReadBook(object sender, RoutedEventArgs args)
    {
        try
        {
            if (await PickOpen(".xlsx", ".xls", ".csv", ".json") is not string path) return;
            var book = await Task.Run(() => PointBook.Load(path));
            if (_closed) return;
            _previewBook = book;
            ShowBooks(book.Name);
            BookList.SelectedIndex = 2;
        }
        catch (Exception ex) { if (!_closed) Notify("导入失败。" + ex.Message); }
    }

    private async void SaveBook(object sender, RoutedEventArgs args)
    {
        if (CurrentBook is not { } book) return;
        var name = InputBox("模板名称", book.Name + " 副本", 80);
        if (await Dialog("保存到本机模板库", name, "保存").ShowAsync() != ContentDialogResult.Primary || _closed) return;
        try
        {
            var copy = book with { Name = name.Text.Trim() };
            copy.Validate();
            if (_books.Any(b => string.Equals(b.Book.Name, copy.Name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("已有同名模板。");
            LocalFiles.Save(Path.Combine(BookLibrary, Guid.NewGuid().ToString("N") + ".json"), copy);
            ShowBooks(copy.Name);
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void ExportBook(object sender, RoutedEventArgs args)
    {
        try
        {
            if (CurrentBook is { } book && await PickSave("PointBook", ".json", "设备点表") is string path) LocalFiles.Save(path, book);
        }
        catch (Exception ex) { if (!_closed) Notify(ex.Message); }
    }

    private async void DeleteBook(object sender, RoutedEventArgs args)
    {
        if (CurrentBook is not { } book || _books[BookList.SelectedIndex].File is not string file) return;
        if (await Dialog("删除本机模板", $"从模板库删除「{book.Name}」？当前主从站配置保持不变。", "删除").ShowAsync() != ContentDialogResult.Primary || _closed) return;
        try { File.Delete(file); ShowBooks(); }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private bool BookBusy()
    {
        if (_busCancel == null && _tcp == null && _csv == null) return false;
        Notify("请先停止主站轮询和记录，断开主站 TCP 连接。");
        return true;
    }

    private async void BuildMaster(object sender, RoutedEventArgs args)
    {
        if (!BookBusy() && CurrentBook is { } book && await ReplaceTemplate(book.Master, false)) BusRole.SelectedItem = MasterRole;
    }

    private async void BuildSlave(object sender, RoutedEventArgs args)
    {
        if (CurrentBook is not { } book) return;
        if (_slave != null) { Notify("请先停止从站监听。"); return; }
        try
        {
            var profile = book.CreateSlave();
            if (await Dialog("生成从站", $"用「{book.Name}」生成 {profile.Stations.Length} 个站，替换全部模拟站及其数据。未指定的初值为 0。", "替换").ShowAsync() != ContentDialogResult.Primary || _closed || _slave != null) return;
            UseProfile(profile, 0);
            BusRole.SelectedItem = SlaveRole;
        }
        catch (Exception ex) { Notify(ex.Message); }
    }

    private async void ShareFields(object sender, RoutedEventArgs args)
    {
        if (BookBusy() || SourceGroup is not { } source) return;
        var target = SelectedGroup;
        try
        {
            if (source.Fields.Length == 0 || target.Group.Bits != source.Bits) throw new ArgumentException("请选择有字段且数据区类型相同的组。");
            var updated = target.Group with { Fields = source.Fields };
            new DeviceTemplate(1, _groups.Select(g => g == target ? updated : g.Group).ToArray()).Validate();
            if (await Dialog("复用解析字段", $"按相对偏移替换主站「{target.Group.Name}」的解析字段，重置该组趋势，地址和周期不变。", "应用").ShowAsync() != ContentDialogResult.Primary || _closed || BookBusy()) return;
            SetFields(target, updated.Fields);
            BusViews.SelectedItem = FieldTab;
            BusRole.SelectedItem = MasterRole;
        }
        catch (Exception ex) { Notify(ex.Message); }
    }
}
