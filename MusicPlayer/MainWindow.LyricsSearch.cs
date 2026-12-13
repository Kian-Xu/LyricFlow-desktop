using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MusicPlayer.Services;
using MusicPlayer.ViewModels;

namespace MusicPlayer
{
    /// <summary>重新搜索歌词：复用新建歌单的遮罩与白色卡片，支持勾选应用/取消恢复与持久化。</summary>
    public partial class MainWindow
    {
        private bool _lyricsSearchBusy;
        private bool _lyricsSearchApplying;
        private bool _lyricsSearchSuppress;
        private LyricsSearchResult? _lyricsSearchAppliedResult;

        public void ShowLyricsSearch()
        {
            if (_vm.CurrentTrack == null) return;

            _lyricsSearchAppliedResult = null;
            LyricsSearchOverlay.Visibility = Visibility.Visible;
            LyricsSearchResults.ItemsSource = null;
            LyricsSearchStatus.Text = "";

            var title = _vm.CurrentTrack.Title ?? "";
            LyricsSearchBox.Text = title;
            LoadLyricsSearchAppliedState();
            LyricsSearchBox.Focus();
            LyricsSearchBox.SelectAll();
            if (!string.IsNullOrWhiteSpace(title)) _ = SearchLyricsAsync();
        }

        private void HideLyricsSearch() => LyricsSearchOverlay.Visibility = Visibility.Collapsed;

        private void LyricsSearchOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 点击卡片外的黑色遮罩关闭。
            if (ReferenceEquals(e.OriginalSource, LyricsSearchOverlay)) HideLyricsSearch();
        }

        private void LyricsSearchClose_Click(object sender, RoutedEventArgs e) => HideLyricsSearch();

        private void LyricsSearchSearch_Click(object sender, RoutedEventArgs e) => _ = SearchLyricsAsync();

        private void LyricsSearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _ = SearchLyricsAsync();
        }

        private async Task SearchLyricsAsync()
        {
            if (_lyricsSearchBusy) return;
            var query = LyricsSearchBox.Text.Trim();
            if (query.Length == 0)
            {
                LyricsSearchStatus.Text = "请输入歌曲名";
                LyricsSearchBox.Focus();
                return;
            }

            SetLyricsSearchBusy(true);
            LyricsSearchStatus.Text = "正在搜索…";
            LyricsSearchResults.ItemsSource = null;
            try
            {
                var ttmlTask = AmllLyricsService.SearchAsync(query);
                var lrcTask = LrclibLyricsService.SearchAsync(query);
                await Task.WhenAll(ttmlTask, lrcTask);

                var results = new List<LyricsSearchResult>();
                foreach (var item in ttmlTask.Result)
                {
                    results.Add(new LyricsSearchResult
                    {
                        Title = item.Title,
                        Artist = item.Artist,
                        Album = item.Album,
                        Tag = "TTML",
                        FileName = item.FileName
                    });
                }
                foreach (var item in lrcTask.Result)
                {
                    results.Add(new LyricsSearchResult
                    {
                        Title = item.Title,
                        Artist = item.Artist,
                        Album = item.Album,
                        Tag = "LRC",
                        LrcText = item.SyncedLyrics
                    });
                }

                LyricsSearchResults.ItemsSource = results;
                LyricsSearchStatus.Text = results.Count == 0
                    ? "没有找到匹配歌词"
                    : $"找到 {results.Count} 条（TTML {ttmlTask.Result.Count} / LRC {lrcTask.Result.Count}）";
            }
            catch (Exception ex)
            {
                LyricsSearchStatus.Text = "搜索失败：" + ex.Message;
            }
            finally
            {
                SetLyricsSearchBusy(false);
            }
        }

        private void SetLyricsSearchBusy(bool busy)
        {
            _lyricsSearchBusy = busy;
            LyricsSearchButton.IsEnabled = !busy;
            LyricsSearchBox.IsEnabled = !busy;
            LyricsSearchResults.IsEnabled = !busy;
        }

        private void LoadLyricsSearchAppliedState()
        {
            if (!_vm.TryGetAppliedManualLyrics(out var title, out var artist, out var album, out var format))
                return;

            LyricsSearchAppliedPanel.Visibility = Visibility.Visible;
            LyricsSearchAppliedTitle.Text = string.IsNullOrWhiteSpace(title) ? "手动歌词" : title;
            LyricsSearchAppliedMeta.Text = string.IsNullOrWhiteSpace(album) ? artist : $"{artist} · {album}";
            LyricsSearchAppliedTag.Text = format;
            _lyricsSearchSuppress = true;
            LyricsSearchAppliedCheckBox.IsChecked = true;
            _lyricsSearchSuppress = false;
        }

        private void UpdateLyricsSearchAppliedPanel(LyricsSearchResult result)
        {
            LyricsSearchAppliedPanel.Visibility = Visibility.Visible;
            LyricsSearchAppliedTitle.Text = string.IsNullOrWhiteSpace(result.Title)
                ? (_vm.CurrentTrack?.Title ?? "手动歌词")
                : result.Title;
            LyricsSearchAppliedMeta.Text = string.IsNullOrWhiteSpace(result.Album)
                ? result.Artist
                : $"{result.Artist} · {result.Album}";
            LyricsSearchAppliedTag.Text = result.Tag;
            _lyricsSearchSuppress = true;
            LyricsSearchAppliedCheckBox.IsChecked = true;
            _lyricsSearchSuppress = false;
        }

        private void ClearLyricsSearchAppliedState()
        {
            _vm.ClearManualLyrics();
            LyricsSearchAppliedPanel.Visibility = Visibility.Collapsed;
            _lyricsSearchSuppress = true;
            LyricsSearchAppliedCheckBox.IsChecked = false;
            _lyricsSearchSuppress = false;
            if (_lyricsSearchAppliedResult != null)
            {
                _lyricsSearchApplying = true;
                _lyricsSearchAppliedResult.IsApplied = false;
                _lyricsSearchApplying = false;
                _lyricsSearchAppliedResult = null;
            }
        }

        private void LyricsSearchApplied_Checked(object sender, RoutedEventArgs e)
        {
            // 加载时回显勾选状态；歌词仍处于已应用状态，无需处理。
        }

        private void LyricsSearchApplied_Unchecked(object sender, RoutedEventArgs e)
        {
            if (_lyricsSearchSuppress) return;
            if (LyricsSearchAppliedPanel.Visibility != Visibility.Visible) return;
            ClearLyricsSearchAppliedState();
            LyricsSearchStatus.Text = "已取消应用，恢复原歌词";
        }

        private async void LyricsSearchResult_Checked(object sender, RoutedEventArgs e)
        {
            if (_lyricsSearchApplying) return;
            if ((sender as FrameworkElement)?.DataContext is not LyricsSearchResult result) return;

            var previous = _lyricsSearchAppliedResult;
            _lyricsSearchApplying = true;
            try
            {
                if (previous != null && !ReferenceEquals(previous, result))
                    previous.IsApplied = false;
                result.IsApplied = true;
                _lyricsSearchAppliedResult = result;
            }
            finally
            {
                _lyricsSearchApplying = false;
            }

            bool ok = await ApplyLyricsSearchResultAsync(result);
            if (!ok)
            {
                _lyricsSearchApplying = true;
                try
                {
                    result.IsApplied = false;
                    if (ReferenceEquals(_lyricsSearchAppliedResult, result)) _lyricsSearchAppliedResult = null;
                }
                finally
                {
                    _lyricsSearchApplying = false;
                }
            }
        }

        private void LyricsSearchResult_Unchecked(object sender, RoutedEventArgs e)
        {
            if (_lyricsSearchApplying) return;
            if ((sender as FrameworkElement)?.DataContext is not LyricsSearchResult result) return;
            if (!ReferenceEquals(_lyricsSearchAppliedResult, result)) return;

            _lyricsSearchAppliedResult = null;
            ClearLyricsSearchAppliedState();
            LyricsSearchStatus.Text = "已取消应用，恢复原歌词";
        }

        private async Task<bool> ApplyLyricsSearchResultAsync(LyricsSearchResult result)
        {
            if (_lyricsSearchBusy) return false;
            SetLyricsSearchBusy(true);
            LyricsSearchStatus.Text = "正在获取歌词…";
            bool ok = false;
            try
            {
                string? text = result.Tag == "TTML"
                    ? await AmllLyricsService.GetTtmlByFileAsync(result.FileName ?? "")
                    : result.LrcText;
                if (string.IsNullOrWhiteSpace(text))
                {
                    LyricsSearchStatus.Text = "歌词获取失败";
                    return false;
                }

                var lines = LrcParser.Parse(text);
                if (lines.Count == 0)
                {
                    LyricsSearchStatus.Text = "歌词解析为空";
                    return false;
                }

                _vm.ApplySearchedLyrics(lines, result.Tag, text, result.Tag,
                    result.Title, result.Artist, result.Album);
                UpdateLyricsSearchAppliedPanel(result);
                LyricsSearchStatus.Text = "已应用";
                ok = true;
            }
            catch (Exception ex)
            {
                LyricsSearchStatus.Text = "应用失败：" + ex.Message;
            }
            finally
            {
                SetLyricsSearchBusy(false);
            }
            return ok;
        }
    }

    public sealed class LyricsSearchResult : INotifyPropertyChanged
    {
        private bool _isApplied;

        public bool IsApplied
        {
            get => _isApplied;
            set
            {
                if (_isApplied == value) return;
                _isApplied = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsApplied)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public string Album { get; init; } = "";
        public string Tag { get; init; } = "";
        public string? FileName { get; init; }
        public string? LrcText { get; init; }
    }
}
