using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using DenoVideoPlayer.Helpers;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.ViewModels;

public sealed record UpdatePromptRequest(string NewVersion, bool ReadyToApply, bool Portable)
{
    // 안내창에 띄운 그 버전의 정보. 수락하면 그 사이 더 새 버전이 확인됐어도 이것을 받는다.
    internal Velopack.UpdateInfo? Info { get; init; }
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly MpvProcessService _mpvProc;
    private readonly MpvIpcClient _ipc = new();
    private readonly PlaylistService _playlistSvc = new();
    private readonly SettingsService _settingsSvc = new();
    private readonly System.Windows.Threading.Dispatcher _ui;
    private readonly CancellationTokenSource _lifetimeCts = new();

    public AppSettings Settings { get; private set; }
    private ObservableCollection<MediaItem> _playlist = new();
    public ObservableCollection<MediaItem> Playlist
    {
        get => _playlist;
        private set => Set(ref _playlist, value);
    }
    public ObservableCollection<RecentItem> Recents { get; } = new();
    private const int MaxRecents = 30;

    // (MouseActivity / MpvMousePos events 폐기 — 이제 MainWindow가 GetCursorPos polling으로 직접 처리.)

    /// <summary>잠깐 띄울 OSD toast. 스크린샷 저장 같은 짧은 confirm용.</summary>
    public event Action<string>? Toast;
    public event Action<UpdatePromptRequest>? UpdatePromptRequested;
    public event Action? RecentToggleRequested;
    public event Action? PlaylistToggleRequested;
    public event Action? PlaylistOrderChanged;
    public event Action? FullscreenToggleRequested;
    public event Action? WindowRestoreRequested;

    public MainViewModel(MpvProcessService mpvProc, AppSettings? startupSettings = null)
    {
        _mpvProc = mpvProc;
        _ui = Application.Current?.Dispatcher
            ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
        Settings = (startupSettings ?? _settingsSvc.Load()).Normalize();
        _volume = Settings.Volume;
        _muted = Settings.Muted;
        _speed = Settings.PlaybackRate;
        _playlistSort = Settings.PlaylistSort;
        _isRecentOpen = false;
        _isPlaylistOpen = false;
        _repeat = Settings.RepeatMode is >= 0 and <= 2 ? (RepeatMode)Settings.RepeatMode : RepeatMode.None;
        _shuffle = Settings.Shuffle;
        LocalizationService.LanguageChanged += OnLanguageChanged;

        // 최근 재생 목록은 우선 메모리에 복원한다. 파일 존재 확인은 첫 render 뒤
        // background에서 수행해 느린 외장/네트워크 경로가 시작 UI를 막지 않게 한다.
        if (Settings.RecentFiles is { Count: > 0 })
        {
            foreach (var p in Settings.RecentFiles)
                Recents.Add(new RecentItem(p));
        }

        PlayPauseCommand = new RelayCommand(TogglePlayPause);
        NextCommand      = new RelayCommand(Next, () => !IsTrimMode && HasNext);
        PrevCommand      = new RelayCommand(Prev, () => !IsTrimMode && HasPrev);
        OpenCommand      = new RelayCommand(OpenDialog);
        OpenFolderCommand = new RelayCommand(OpenFolderDialog);
        MuteCommand      = new RelayCommand(() => IsMuted = !IsMuted);
        FullscreenCommand= new RelayCommand(() => FullscreenToggleRequested?.Invoke());
        ExitFullscreenCommand = new RelayCommand(() =>
        {
            // ESC 우선순위: 편집 모드 > 풀스크린. 둘 다 활성이면 편집 모드만 빠짐.
            if (IsTrimMode) { CancelTrimModeCommand?.Execute(null); return; }
            WindowRestoreRequested?.Invoke();
        });
        ScreenshotCommand= new RelayCommand(TakeScreenshot);
        AlwaysOnTopCommand=new RelayCommand(() => IsAlwaysOnTop = !IsAlwaysOnTop);
        ToggleRecentCommand = new RelayCommand(() => RecentToggleRequested?.Invoke());
        TogglePlaylistCommand = new RelayCommand(() => PlaylistToggleRequested?.Invoke());
        SetPlaylistSortCommand = new RelayCommand(parameter =>
        {
            if (parameter is PlaylistSortMode mode)
                _ = SetPlaylistSortAsync(mode);
        });
        CycleRepeatCommand = new RelayCommand(() => Repeat = Repeat switch
        {
            RepeatMode.None      => RepeatMode.RepeatAll,
            RepeatMode.RepeatAll => RepeatMode.RepeatOne,
            _                    => RepeatMode.None
        });
        SetRepeatNoneCommand = new RelayCommand(() => Repeat = RepeatMode.None);
        SetRepeatAllCommand  = new RelayCommand(() => Repeat = RepeatMode.RepeatAll);
        SetRepeatOneCommand  = new RelayCommand(() => Repeat = RepeatMode.RepeatOne);
        ToggleShuffleCommand = new RelayCommand(() => Shuffle = !Shuffle);
        Seek5ForwardCommand   = new RelayCommand(() => SeekBy(5));
        Seek5BackwardCommand  = new RelayCommand(() => SeekBy(-5));
        Seek30ForwardCommand  = new RelayCommand(() => SeekBy(30));
        Seek30BackwardCommand = new RelayCommand(() => SeekBy(-30));
        VolumeUpCommand   = new RelayCommand(() => Volume = Math.Min(100, Volume + 5));
        VolumeDownCommand = new RelayCommand(() => Volume = Math.Max(0,   Volume - 5));
        FrameStepCommand  = new RelayCommand(() => _ = _ipc.FrameStep());
        FrameBackCommand  = new RelayCommand(() => _ = _ipc.FrameBackStep());
        IncreaseSpeedCommand = new RelayCommand(() => Speed = Math.Min(4.0, Math.Round(Speed + 0.25, 2)));
        DecreaseSpeedCommand = new RelayCommand(() => Speed = Math.Max(0.25, Math.Round(Speed - 0.25, 2)));
        ResetSpeedCommand    = new RelayCommand(() => SetSpeedForce(1.0));
        // 메뉴 preset에서 호출 — CommandParameter로 문자열 "0.5"/"1.25" 등 전달, 안전하게 parse 후 force-set.
        SetSpeedCommand      = new RelayCommand(p =>
        {
            if (p is double d) { SetSpeedForce(d); return; }
            if (p is string s && double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v)) SetSpeedForce(v);
        });
        ApplyUpdateCommand = new RelayCommand(_ => _ = ApplyPendingUpdateAsync(),
            _ => IsUpdateAvailable && !_applyingUpdate);

        // 자막 / 오디오 트랙 — mpv 측 사이클. UI에 트랙 list까지 띄우면 무거워지므로 키만.
        // 미디어 없을 때 toast가 misleading하지 않게 가드. 자막은 비디오 전용, 오디오 사이클은 오디오/비디오 둘 다.
        CycleSubtitleCommand           = new RelayCommand(() =>
        {
            if (CurrentMedia is null || CurrentMedia.Kind != MediaKind.Video)
            { Toast?.Invoke(L("NoSubtitleForMedia")); return; }
            _ = _ipc.CycleSubtitle();           Toast?.Invoke(L("SubtitleTrackNext"));
        });
        ToggleSubtitleVisibilityCommand= new RelayCommand(() =>
        {
            if (CurrentMedia is null || CurrentMedia.Kind != MediaKind.Video)
            { Toast?.Invoke(L("NoSubtitleForMedia")); return; }
            _ = _ipc.CycleSubtitleVisibility(); Toast?.Invoke(L("SubtitleVisibilityToggle"));
        });
        CycleAudioCommand              = new RelayCommand(() =>
        {
            if (CurrentMedia is null || CurrentMedia.Kind == MediaKind.Image)
            { Toast?.Invoke(L("NoPlayingMedia")); return; }
            _ = _ipc.CycleAudio();              Toast?.Invoke(L("AudioTrackNext"));
        });

        // ─── 잘라내기 (ffmpeg stream copy, 무손실, 키프레임 단위) ───
        SetTrimInCommand = new RelayCommand(() =>
        {
            if (CurrentMedia is null || CurrentMedia.Kind == MediaKind.Image)
            { Toast?.Invoke(L("ImageCannotTrim")); return; }
            TrimInSec = TimePos;
            Toast?.Invoke($"IN  {Helpers.TimeFormat.Seconds(TimePos)}");
        });
        SetTrimOutCommand = new RelayCommand(() =>
        {
            if (CurrentMedia is null || CurrentMedia.Kind == MediaKind.Image)
            { Toast?.Invoke(L("ImageCannotTrim")); return; }
            // OUT을 잡으면 미리듣기가 IN으로 돌아가 TimePos가 바뀐다.
            var outSec = TimePos;
            TrimOutSec = outSec;
            Toast?.Invoke($"OUT {Helpers.TimeFormat.Seconds(outSec)}");
        });
        ClearTrimCommand = new RelayCommand(() =>
        {
            TrimInSec = null; TrimOutSec = null;
            _ = _ipc.ClearAbLoop();
            Toast?.Invoke(L("TrimPointsCleared"));
        });
        ExecuteTrimCommand = new RelayCommand(async _ => await ExecuteTrimAsync(TrimOutputMode.Clip),
            _ => CanExecuteTrim());
        ExtractAudioOnlyCommand = new RelayCommand(async _ => await ExecuteTrimAsync(TrimOutputMode.AudioOnly),
            _ => CanExecuteTrimOutput(TrimOutputMode.AudioOnly));
        ExtractVideoOnlyCommand = new RelayCommand(async _ => await ExecuteTrimAsync(TrimOutputMode.VideoOnly),
            _ => CanExecuteTrimOutput(TrimOutputMode.VideoOnly));

        // 가위 버튼 = 편집 모드 토글. !IsTrimMode면 진입 (IN=0, OUT=Duration 기본),
        // IsTrimMode && HasTrimRange면 실행 후 exit, IsTrimMode && !HasTrimRange면 cancel.
        ToggleTrimModeCommand = new RelayCommand(async _ =>
        {
            if (CurrentMedia is null) { Toast?.Invoke(L("NoPlayingMedia")); return; }
            if (CurrentMedia.Kind == MediaKind.Image) { Toast?.Invoke(L("ImageCannotTrim")); return; }
            if (_trimBusy) return;

            if (!IsTrimMode)
            {
                // 진입: 기본 IN=0, OUT=Duration (사용자가 양쪽 핸들 드래그로 조정)
                TrimInSec = 0;
                TrimOutSec = Duration > 0 ? Duration : null;
                IsTrimMode = true;
                ApplyTrimLoop();  // mpv ab-loop set → IN~OUT 자동 루프
                Toast?.Invoke(L("TrimModeEntered"));
            }
            else
            {
                // 가위 두 번째 클릭 = 편집 모드 취소 (저장 안 함).
                // 저장은 별도 Save 버튼이 ExecuteTrimCommand 호출.
                IsTrimMode = false;
                TrimInSec = null; TrimOutSec = null;
                _ = _ipc.ClearAbLoop();  // mpv 구간 루프 해제
                Toast?.Invoke(L("TrimModeExited"));
                await Task.CompletedTask;
            }
        });
        CancelTrimModeCommand = new RelayCommand(() =>
        {
            if (!IsTrimMode) return;
            // 편집을 직접 취소할 때만 내보내기를 멈춘다. 다른 파일로 넘어가는 것은 취소가 아니다.
            _exportCts?.Cancel();
            IsTrimMode = false;
            TrimInSec = null; TrimOutSec = null;
            _ = _ipc.ClearAbLoop();
            Toast?.Invoke(L("TrimModeCanceled"));
        });

        _ipc.PropertyChanged += OnMpvPropertyChanged;
        _ipc.EndFile        += OnEndFile;
        _ipc.FileLoaded     += OnFileLoaded;
        _ipc.Disconnected   += () => OnUi(() =>
        {
            if (_ipc.IsConnected) return;
            // Failed 상태(예: mpv crash 메시지)는 보존. 그 외엔 NoFile로.
            if (State != PlayerState.Failed) State = PlayerState.NoFile;
        });
    }

    /// <summary>마지막으로 연결한 mpv가 탐색 페이드(DENO 빌드)를 받아들였는지.</summary>
    public bool MpvSeekFadeSupported { get; private set; }

    public async Task<bool> ConnectIpcAsync()
    {
        Services.AppLog.Info($"IPC connect attempt pipe={_mpvProc.PipeName}");
        var ok = await _ipc.ConnectAsync(
            _mpvProc.PipeName,
            TimeSpan.FromSeconds(5),
            _lifetimeCts.Token);
        if (_lifetimeCts.IsCancellationRequested) return false;
        if (!ok)
        {
            Services.AppLog.Error("IPC connect failed (timeout)");
            SetLocalizedFailure(PlayerFailureKind.Backend, "MpvIpcFailed");
            return false;
        }
        Services.AppLog.Info("IPC connected");
        if (await InitializeIpcAsync()) return true;

        Services.AppLog.Error("IPC initialization failed");
        SetLocalizedFailure(PlayerFailureKind.Backend, "MpvIpcFailed");
        return false;
    }

    private async Task<bool> InitializeIpcAsync()
    {
        // 초기 상태 적용 + 관찰 등록
        try
        {
            InvalidateRendererVideoTransformCache();
            SetRendererVideoTransform(1.0, 0.0, 0.0);
            await _ipc.SetVolume(Volume);
            await _ipc.SetMute(IsMuted);
            await _ipc.SetSpeed(Speed);
            // 시작 시 mpv loop-file을 우리 Repeat 모드와 sync (settings에서 RepeatOne 복원된 경우 등)
            await _ipc.CommandAsync("set_property", "loop-file",
                _repeat == RepeatMode.RepeatOne ? "inf" : "no");
            // mpv는 탐색·파일 전환 때 소리를 끊고 새 소리를 바로 붙여 틱 소리를 낸다. DENO 빌드 mpv는 출력 단계에서
            // 15ms 페이드로 이어 붙인다. 일반 빌드는 이 옵션을 몰라 거절하지만 재생에는 영향이 없다.
            try
            {
                await _ipc.CommandAsync("set_property", "audio-seek-fade", 0.015);
                MpvSeekFadeSupported = true;
            }
            catch (IOException ex) when (_ipc.IsConnected)
            {
                MpvSeekFadeSupported = false;
                Services.AppLog.Info($"mpv without seek fade: {ex.Message}");
            }

            await _ipc.ObserveProperty("time-pos");
            await _ipc.ObserveProperty("duration");
            await _ipc.ObserveProperty("pause");
            await _ipc.ObserveProperty("volume");
            await _ipc.ObserveProperty("mute");
            await _ipc.ObserveProperty("speed");
            await _ipc.ObserveProperty("filename");
            await _ipc.ObserveProperty("path");
            await _ipc.ObserveProperty("media-title");
            await _ipc.ObserveProperty("eof-reached");
            await _ipc.ObserveProperty("file-format");
            await _ipc.ObserveProperty("seekable");
            await _ipc.ObserveProperty("dwidth");
            await _ipc.ObserveProperty("dheight");
            // mouse-pos는 더 이상 observe 안 함 — GetCursorPos polling으로 우회
            return _ipc.IsConnected && !_lifetimeCts.IsCancellationRequested;
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"IPC initialization incomplete: {ex.Message}");
            return false;
        }
    }

    // ============================================================
    // public bindable state
    // ============================================================

    private PlayerState _state = PlayerState.NoFile;
    public PlayerState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            if (value != PlayerState.Failed)
                FailureKind = PlayerFailureKind.None;
            if (value == PlayerState.Loading) WatchSlowLoad();
            else _isSlowLoad = false;
            Raise(nameof(ShowsPlayIcon));
            Raise(nameof(IsAudioPlayback));
            Raise(nameof(IsVideoSurfaceVisible));
            Raise(nameof(IsFirstRunPreparing));
            Raise(nameof(IsLoading));
            Raise(nameof(IsBottomBarVisible));
            Raise(nameof(LoadingTitle));
            Raise(nameof(LoadingHint));
            RaiseTrimExportCommands();
        }
    }

    private string _statusMessage = "";
    private string? _statusMessageKey;
    private object?[] _statusMessageArgs = Array.Empty<object?>();
    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            _statusMessageKey = null;
            _statusMessageArgs = Array.Empty<object?>();
            Set(ref _statusMessage, value);
        }
    }

    public void SetLocalizedStatus(string key, params object?[] args)
    {
        _statusMessageKey = key;
        _statusMessageArgs = args.Length == 0
            ? Array.Empty<object?>()
            : args.ToArray();
        Set(ref _statusMessage, LF(key, _statusMessageArgs), nameof(StatusMessage));
    }

    private PlayerFailureKind _failureKind;
    public PlayerFailureKind FailureKind
    {
        get => _failureKind;
        private set
        {
            if (!Set(ref _failureKind, value)) return;
            Raise(nameof(FailureTitle));
            Raise(nameof(CanRetryBackend));
            Raise(nameof(CanOpenAnotherFileOnFailure));
            Raise(nameof(CanGoNextOnFailure));
        }
    }

    public string FailureTitle => L(FailureKind == PlayerFailureKind.Backend
        ? "PlaybackEngineFailed"
        : "PlaybackFailed");
    public bool CanRetryBackend => PlayerFailurePolicy.CanRetryBackend(FailureKind);
    public bool CanOpenAnotherFileOnFailure =>
        PlayerFailurePolicy.CanOpenAnotherFile(FailureKind);
    public bool CanGoNextOnFailure =>
        PlayerFailurePolicy.CanGoNext(FailureKind, HasMedia);
    public bool IsBackendConnected => _ipc.IsConnected;

    public void SetLocalizedFailure(
        PlayerFailureKind kind,
        string key,
        params object?[] args)
    {
        FailureKind = kind;
        SetLocalizedStatus(key, args);
        State = PlayerState.Failed;
    }

    private string _fileNameDisplay = "";
    public string FileNameDisplay { get => _fileNameDisplay; private set => Set(ref _fileNameDisplay, value); }

    private string _folderDisplay = "";
    public string FolderDisplay { get => _folderDisplay; private set => Set(ref _folderDisplay, value); }

    private PlaylistSortMode _playlistSort;
    private int _playlistRevision;
    private int _playlistSortRequestRevision;
    private int _openRequestRevision;
    private CancellationTokenSource? _playlistLoadCts;
    private MediaItem? _pendingPlaylistMedia;
    private int _pendingPlaylistRevision;
    private string? _pendingPlaylistEndReason;
    private System.Windows.Threading.DispatcherOperation? _playlistSortSaveOperation;

    public PlaylistSortMode PlaylistSort => _playlistSort;
    public string PlaylistSortDisplay => _playlistSort switch
    {
        PlaylistSortMode.CreatedDescending => L("PlaylistSortNewestFirst"),
        PlaylistSortMode.CreatedAscending => L("PlaylistSortOldestFirst"),
        _ => L("PlaylistSortNameAscending")
    };

    private MediaItem? _currentMedia;
    public MediaItem? CurrentMedia
    {
        get => _currentMedia;
        private set
        {
            if (!Set(ref _currentMedia, value)) return;
            ResetVideoDisplaySize();
            Raise(nameof(HasMedia));
            Raise(nameof(CanGoNextOnFailure));
            Raise(nameof(HasNext));
            Raise(nameof(HasPrev));
            Raise(nameof(CanZoomVideo));
            Raise(nameof(IsAudioPlayback));
            Raise(nameof(IsVideoSurfaceVisible));
            Raise(nameof(IsFirstRunPreparing));
            Raise(nameof(IsBottomBarVisible));
            Raise(nameof(LoadingTitle));
            Raise(nameof(LoadingHint));
        }
    }

    /// <summary>오디오 파일을 재생/로딩 중 — 음표 오버레이를 띄울 조건.</summary>
    public bool IsAudioPlayback =>
        CurrentMedia?.Kind == MediaKind.Audio &&
        State is PlayerState.Playing or PlayerState.Paused or PlayerState.Ready or PlayerState.Loading;

    public string AudioStatus => L(
        IsAtEnd ? "AudioEnded" :
        IsPaused ? "AudioPaused" : "AudioPlaying");

    /// <summary>재생 버튼이 ▶ 모양이어야 하는 때 — 재생 중인 것이 없으면 모두 해당한다.</summary>
    public bool ShowsPlayIcon => IsPaused || IsAtEnd ||
        State is PlayerState.NoFile or PlayerState.Dragging or PlayerState.Failed;

    /// <summary>mpv child hwnd를 보여야 할 조건 — 비디오/이미지일 때만. 오디오는 Hidden.</summary>
    public bool IsVideoSurfaceVisible =>
        CurrentMedia?.Kind is MediaKind.Video or MediaKind.Image &&
        (State is PlayerState.Playing or PlayerState.Paused or PlayerState.Ready ||
         State == PlayerState.Loading && !_isSlowLoad);

    // 1초 안의 대기는 따로 알리지 않아도 흐름이 끊기지 않는다(Nielsen의 응답 시간 한계). 그보다 늦어지면
    // 검은 네이티브 영상 창을 치워 그 뒤의 로딩 카드를 보여 준다.
    private const int SlowLoadCardDelayMs = 1000;
    private bool _isSlowLoad;
    private int _slowLoadWatch;
    internal Func<TimeSpan, CancellationToken, Task> SlowLoadWait { get; set; } = Task.Delay;

    private async void WatchSlowLoad()
    {
        var watch = ++_slowLoadWatch;
        try { await SlowLoadWait(TimeSpan.FromMilliseconds(SlowLoadCardDelayMs), _lifetimeCts.Token); }
        catch (OperationCanceledException) { return; }
        OnUi(() =>
        {
            if (watch != _slowLoadWatch || State != PlayerState.Loading) return;
            _isSlowLoad = true;
            Raise(nameof(IsVideoSurfaceVisible));
        });
    }

    public bool IsFirstRunPreparing => State == PlayerState.Loading && CurrentMedia is null;
    public bool IsLoading => State == PlayerState.Loading;
    public bool IsBottomBarVisible => !IsFirstRunPreparing;
    public string LoadingTitle =>
        IsFirstRunPreparing
            ? L("FirstRunPreparingTitle")
            : L("Loading");
    public string LoadingHint =>
        IsFirstRunPreparing
            ? L("FirstRunPreparingHint")
            : "";
    public bool HasMedia => CurrentMedia is not null;
    // ⏭/⏮은 자동 진행과 같은 same-kind 규칙을 따른다. 영상 + png + 영상2 폴더에서 영상 보다가
    // ⏭ 누르면 png가 아니라 영상2로. RepeatAll이면 마지막 곡에서도 처음으로 wrap (자동 EOF와 일치).
    public bool HasNext  => CurrentIndex >= 0 &&
                            (NextOfSameKind() is not null ||
                             (Repeat == RepeatMode.RepeatAll && FirstOfSameKind() is { } first && first != CurrentMedia));
    public bool HasPrev  => CurrentIndex >= 0 &&
                            (PrevOfSameKind() is not null ||
                             (Repeat == RepeatMode.RepeatAll && LastOfSameKind() is { } last && last != CurrentMedia));

    public int CurrentIndex
    {
        get
        {
            if (CurrentMedia is null) return -1;
            return _playlistSvc.IndexOf(Playlist, CurrentMedia.FullPath);
        }
    }

    private double _timePos;
    public double TimePos
    {
        get => _timePos;
        set
        {
            if (!Set(ref _timePos, value)) return;
            Raise(nameof(TimePosDisplay));
            Raise(nameof(SeekPosition));
        }
    }
    public string TimePosDisplay => TimeFormat.Seconds(_timePos);

    private double _duration;
    public double Duration
    {
        get => _duration;
        set
        {
            if (!Set(ref _duration, value)) return;
            Raise(nameof(DurationDisplay));
            Raise(nameof(SeekMaximum));
            Raise(nameof(SeekPosition));
        }
    }
    /// <summary>WPF Slider는 최댓값이 0이면 막대를 꽉 채워 그린다. 길이를 모를 때는 빈 막대로 둔다.</summary>
    public double SeekMaximum => _duration > 0 ? _duration : 1;
    public double SeekPosition => _duration > 0 ? _timePos : 0;
    public string DurationDisplay => TimeFormat.Seconds(_duration);

    private bool _isPaused;
    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (!Set(ref _isPaused, value)) return;
            Raise(nameof(AudioStatus));
            Raise(nameof(ShowsPlayIcon));
            if (State is PlayerState.Playing or PlayerState.Paused or PlayerState.Ready)
                State = value ? PlayerState.Paused : PlayerState.Playing;
        }
    }

    private double _volume = 70;
    public double Volume
    {
        get => _volume;
        set
        {
            var v = Math.Clamp(value, 0, 100);
            if (!Set(ref _volume, v)) return;
            Settings.Volume = (int)Math.Round(v);
            _ = _ipc.SetVolume(v);
            // 변경 시 자동으로 mute 해제
            if (v > 0 && IsMuted) IsMuted = false;
        }
    }

    private bool _muted;
    public bool IsMuted
    {
        get => _muted;
        set
        {
            if (!Set(ref _muted, value)) return;
            Settings.Muted = value;
            _ = _ipc.SetMute(value);
        }
    }

    private double _speed = 1.0;
    public double Speed
    {
        get => _speed;
        set
        {
            var v = Math.Clamp(value, 0.25, 4.0);
            if (!Set(ref _speed, v)) return;
            Settings.PlaybackRate = v;
            _ = _ipc.SetSpeed(v);
            Raise(nameof(SpeedDisplay));
        }
    }
    public string SpeedDisplay => _speed == 1.0 ? "1.0x" : _speed.ToString("0.00") + "x";

    public bool CanZoomVideo => CurrentMedia?.Kind is MediaKind.Video or MediaKind.Image;

    private double _videoDisplayWidth;
    private double _videoDisplayHeight;
    private readonly object _rendererTransformLock = new();
    private bool _rendererTransformFlushRunning;
    private double _pendingRendererZoom = double.NaN;
    private double _pendingRendererPanX = double.NaN;
    private double _pendingRendererPanY = double.NaN;
    private double _lastRendererZoom = double.NaN;
    private double _lastRendererPanX = double.NaN;
    private double _lastRendererPanY = double.NaN;
    private const double RendererTransformEpsilon = 0.0001;
    private const int RendererTransformFrameIntervalMs = 16;
    public double VideoDisplayAspectRatio =>
        _videoDisplayWidth > 0 && _videoDisplayHeight > 0
            ? _videoDisplayWidth / _videoDisplayHeight
            : 0;

    public void SetRendererVideoTransform(double scale, double panX, double panY)
    {
        var safeScale = Math.Clamp(scale, 1.0, 8.0);
        var zoom = safeScale <= 1.0001 ? 0.0 : Math.Log(safeScale, 2.0);
        var safePanX = safeScale <= 1.0001 ? 0.0 : Math.Clamp(panX, -1.0, 1.0);
        var safePanY = safeScale <= 1.0001 ? 0.0 : Math.Clamp(panY, -1.0, 1.0);

        var shouldStartFlush = false;
        lock (_rendererTransformLock)
        {
            _pendingRendererZoom = zoom;
            _pendingRendererPanX = safePanX;
            _pendingRendererPanY = safePanY;
            if (!_rendererTransformFlushRunning)
            {
                _rendererTransformFlushRunning = true;
                shouldStartFlush = true;
            }
        }

        if (shouldStartFlush)
            _ = FlushRendererVideoTransformAsync();
    }

    private async Task FlushRendererVideoTransformAsync()
    {
        while (true)
        {
            // wheel/pan 이벤트가 renderer보다 빠르게 들어와도 한 display frame 동안
            // 최신 목표값만 남긴다. mpv pipe에 오래된 방향의 transform이 쌓이지 않는다.
            await Task.Delay(RendererTransformFrameIntervalMs).ConfigureAwait(false);

            double zoom;
            double panX;
            double panY;
            lock (_rendererTransformLock)
            {
                zoom = _pendingRendererZoom;
                panX = _pendingRendererPanX;
                panY = _pendingRendererPanY;
            }

            await SendRendererVideoTransformIfChangedAsync(zoom, panX, panY).ConfigureAwait(false);

            lock (_rendererTransformLock)
            {
                if (NearlyEqual(_pendingRendererZoom, zoom) &&
                    NearlyEqual(_pendingRendererPanX, panX) &&
                    NearlyEqual(_pendingRendererPanY, panY))
                {
                    _rendererTransformFlushRunning = false;
                    return;
                }
            }
        }
    }

    private async Task SendRendererVideoTransformIfChangedAsync(double zoom, double panX, double panY)
    {
        if (!_ipc.IsConnected)
        {
            InvalidateRendererVideoTransformCache();
            return;
        }

        var exactReset = zoom == 0.0 && panX == 0.0 && panY == 0.0;
        var sendZoom = double.IsNaN(_lastRendererZoom) ||
                       (exactReset ? _lastRendererZoom != 0.0 : !NearlyEqual(_lastRendererZoom, zoom));
        var sendPanX = double.IsNaN(_lastRendererPanX) ||
                       (exactReset ? _lastRendererPanX != 0.0 : !NearlyEqual(_lastRendererPanX, panX));
        var sendPanY = double.IsNaN(_lastRendererPanY) ||
                       (exactReset ? _lastRendererPanY != 0.0 : !NearlyEqual(_lastRendererPanY, panY));
        var commands = new List<object[]>(3);
        if (sendZoom) commands.Add(["set_property", "video-zoom", zoom]);
        if (sendPanX) commands.Add(["set_property", "video-pan-x", panX]);
        if (sendPanY) commands.Add(["set_property", "video-pan-y", panY]);
        if (commands.Count == 0)
            return;

        if (!await _ipc.TrySendBatchAsync(commands.ToArray()).ConfigureAwait(false))
        {
            InvalidateRendererVideoTransformCache();
            return;
        }

        if (sendZoom) _lastRendererZoom = zoom;
        if (sendPanX) _lastRendererPanX = panX;
        if (sendPanY) _lastRendererPanY = panY;
    }

    private void InvalidateRendererVideoTransformCache()
    {
        _lastRendererZoom = double.NaN;
        _lastRendererPanX = double.NaN;
        _lastRendererPanY = double.NaN;
    }

    private static bool NearlyEqual(double a, double b) =>
        Math.Abs(a - b) <= RendererTransformEpsilon;

    /// <summary>
    /// 메뉴 preset / reset 버튼 전용. 일반 Speed setter는 동일값이면 early-return이라
    /// "이미 1.0인데 1.0 다시 click" 같은 케이스에서 IPC가 안 보내져 dead처럼 보임.
    /// 여기서는 항상 IPC SetSpeed 보내고 SpeedDisplay raise.
    /// </summary>
    private void SetSpeedForce(double value)
    {
        var v = Math.Round(Math.Clamp(value, 0.25, 4.0), 2);
        _speed = v;
        Settings.PlaybackRate = v;
        _ = _ipc.SetSpeed(v);
        Raise(nameof(Speed));
        Raise(nameof(SpeedDisplay));
    }

    private bool _isFullscreen;
    public bool IsFullscreen { get => _isFullscreen; set => Set(ref _isFullscreen, value); }
    private bool _isWindowExpanded;
    public bool IsWindowExpanded { get => _isWindowExpanded; set => Set(ref _isWindowExpanded, value); }

    // 자동 update 후보. UpdaterService.CheckAsync가 새 버전 발견 시 채워줌.
    // UI: TopBar에 update button visible 여부 binding.
    private Velopack.UpdateInfo? _pendingUpdate;
    private bool _updateReadyToApply;
    private bool _updatePortable;
    private bool _applyingUpdate;
    private string? _promptedUpdateVersion;
    private bool _isUpdateAvailable;
    internal Services.UpdateCheckState UpdateState { get; set; } = Services.UpdateCheckState.Default;
    internal Func<Velopack.UpdateInfo?, Func<string[]?>, Task<Services.UpdateApplyResult>> UpdateApplier { get; set; }
        = (info, restartArguments) => Services.UpdaterService.ApplyAsync(info, restartArguments);
    public event Action? CloseForUpdateRequested;
    public bool IsUpdateAvailable
    {
        get => _isUpdateAvailable;
        set { if (Set(ref _isUpdateAvailable, value)) { Raise(nameof(UpdateTooltip)); ApplyUpdateCommand.RaiseCanExecuteChanged(); } }
    }
    private string? _updateNewVersion;
    public string? UpdateNewVersion
    {
        get => _updateNewVersion;
        set { if (Set(ref _updateNewVersion, value)) Raise(nameof(UpdateTooltip)); }
    }
    public string UpdateTooltip => _isUpdateAvailable && _updateNewVersion is not null
        ? (_updatePortable
            ? LF("UpdatePortableAvailable", _updateNewVersion)
            : _updateReadyToApply
                ? LF("UpdateReady", _updateNewVersion)
                : LF("UpdateAvailable", _updateNewVersion))
        : L("UpdateChecking");
    /// <summary>UpdaterService 결과를 받아서 state 갱신 + UI에 button 표시 trigger.</summary>
    public void SetPendingUpdate(
        string newVersion,
        Velopack.UpdateInfo? info,
        bool readyToApply = false,
        bool portable = false)
    {
        OnUi(() =>
        {
            if (UpdateState.IsDismissed(newVersion))
            {
                IsUpdateAvailable = false;
                return;
            }

            _pendingUpdate = info;
            _updateReadyToApply = readyToApply;
            _updatePortable = portable;
            UpdateNewVersion = newVersion;
            Raise(nameof(UpdateTooltip));
            IsUpdateAvailable = true;

            if (!string.Equals(_promptedUpdateVersion, newVersion, StringComparison.OrdinalIgnoreCase))
                PromptPendingUpdate();
        });
    }

    private void PromptPendingUpdate()
    {
        _promptedUpdateVersion = UpdateNewVersion;
        UpdatePromptRequested?.Invoke(
            new UpdatePromptRequest(UpdateNewVersion!, _updateReadyToApply, _updatePortable) { Info = _pendingUpdate });
    }

    // 안내창이 떠 있는 동안 확인된 더 새 버전은 창이 그 안내를 띄우지 못하므로, 답을 받은 뒤 다시 안내한다.
    private bool OfferNewerThan(UpdatePromptRequest shown)
    {
        if (!IsUpdateAvailable ||
            string.Equals(shown.NewVersion, UpdateNewVersion, StringComparison.OrdinalIgnoreCase))
            return false;
        PromptPendingUpdate();
        return true;
    }

    /// <param name="shown">사용자가 수락한 안내창. 없으면(상단 버튼) 지금 보이는 버전을 적용한다.</param>
    public async Task ApplyPendingUpdateAsync(UpdatePromptRequest? shown = null)
    {
        if (_applyingUpdate) return;
        _applyingUpdate = true;
        ApplyUpdateCommand.RaiseCanExecuteChanged();
        var restartScheduled = false;
        try
        {
            var result = await UpdateApplier(
                shown is null ? _pendingUpdate : shown.Info,
                () => Services.UpdaterService.RestartArguments(CurrentMedia?.FullPath)).ConfigureAwait(false);
            if (result == Services.UpdateApplyResult.Failed)
                OnUi(() => Toast?.Invoke(L("UpdateApplyFailed")));
            else if (result == Services.UpdateApplyResult.RestartScheduled)
            {
                restartScheduled = true;
                OnUi(() => CloseForUpdateRequested?.Invoke());
            }
        }
        finally
        {
            if (!restartScheduled)
                OnUi(() =>
                {
                    _applyingUpdate = false;
                    ApplyUpdateCommand.RaiseCanExecuteChanged();
                    if (shown is not null) OfferNewerThan(shown);
                });
        }
    }

    public void DismissPendingUpdate(UpdatePromptRequest? shown = null)
    {
        OnUi(() =>
        {
            if ((shown?.NewVersion ?? UpdateNewVersion) is { Length: > 0 } version)
                UpdateState.Dismiss(version);
            if (shown is not null && OfferNewerThan(shown)) return;
            _promptedUpdateVersion = null;
            IsUpdateAvailable = false;
        });
    }

    private bool _isAlwaysOnTop;
    public bool IsAlwaysOnTop
    {
        get => _isAlwaysOnTop;
        set { if (Set(ref _isAlwaysOnTop, value)) Settings.AlwaysOnTop = value; }
    }

    private bool _isRecentOpen;
    public bool IsRecentOpen
    {
        get => _isRecentOpen;
        private set => Set(ref _isRecentOpen, value);
    }
    public void SetRecentOpen(bool open) => IsRecentOpen = open;

    private bool _isPlaylistOpen;
    public bool IsPlaylistOpen
    {
        get => _isPlaylistOpen;
        private set => Set(ref _isPlaylistOpen, value);
    }
    public void SetPlaylistOpen(bool open) => IsPlaylistOpen = open;

    // ────────────────────────────────────────────────────────
    // Repeat / Shuffle
    // ────────────────────────────────────────────────────────
    private RepeatMode _repeat = RepeatMode.None;
    public RepeatMode Repeat
    {
        get => _repeat;
        set
        {
            if (!Set(ref _repeat, value)) return;
            Settings.RepeatMode = (int)value;
            Raise(nameof(RepeatGlyph));
            Raise(nameof(RepeatTooltip));
            Raise(nameof(IsRepeatActive));
            Raise(nameof(IsRepeatNone));
            Raise(nameof(IsRepeatOne));
            Raise(nameof(IsRepeatAll));
            // RepeatAll 켜면 마지막 곡에서도 ⏭ 활성. 끄면 비활성. HasNext/HasPrev 다시 평가.
            Raise(nameof(HasNext));
            Raise(nameof(HasPrev));
            NextCommand.RaiseCanExecuteChanged();
            PrevCommand.RaiseCanExecuteChanged();
            Services.AppLog.Info($"Repeat set -> {value}");
            _ = SyncLoopFileToMpv();
        }
    }

    /// <summary>
    /// mpv loop-file을 현재 Repeat 모드와 강제 동기화 + 즉시 동작 변화도 시도.
    ///   None       → loop-file=no.
    ///   RepeatAll  → loop-file=no (전체 반복은 우리가 OnEndFile에서 wrap).
    ///   RepeatOne  → loop-file=inf (mpv가 자체 loop).
    /// CommandAsync로 응답 확인. 응답 받은 뒤 mpv 쪽에서 실제 값 읽어 한 번 더 검증.
    /// </summary>
    private async Task SyncLoopFileToMpv()
    {
        var val = _repeat == RepeatMode.RepeatOne ? "inf" : "no";
        if (!_ipc.IsConnected) return;
        try
        {
            await _ipc.CommandAsync("set_property", "loop-file", val);
            Services.AppLog.Info($"  mpv loop-file <= {val} OK");

            // 검증: mpv가 실제로 받았는지 readback
            try
            {
                var got = await _ipc.CommandAsync("get_property", "loop-file");
                var gotStr = got.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => got.GetString(),
                    System.Text.Json.JsonValueKind.Number => got.GetRawText(),
                    System.Text.Json.JsonValueKind.False  => "no",
                    _ => got.ToString()
                };
                Services.AppLog.Info($"  mpv loop-file readback = {gotStr}");
            }
            catch { /* 검증 실패는 무해 */ }
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"  mpv loop-file <= {val} FAILED: {ex.Message}");
        }
    }
    public bool IsRepeatActive => _repeat != RepeatMode.None;
    public bool IsRepeatNone   => _repeat == RepeatMode.None;
    public bool IsRepeatOne    => _repeat == RepeatMode.RepeatOne;
    public bool IsRepeatAll    => _repeat == RepeatMode.RepeatAll;
    /// <summary>
    /// Segoe MDL2 Assets 글리프 (Fluent Icons도 동일 코드).
    ///   None / RepeatAll →  (RepeatAll: 좌→우 루프 화살표)
    ///   RepeatOne        →  (RepeatOne: 루프 + "1")
    /// 색상으로 None ↔ Active를 구분. \u-escape로 BAML 인코딩 손상 위험 차단.
    /// </summary>
    public string RepeatGlyph => _repeat switch
    {
        RepeatMode.RepeatOne => "",   // Repeat1
        _ => ""                        // RepeatAll
    };
    public string RepeatTooltip => _repeat switch
    {
        RepeatMode.None      => L("RepeatTooltipNone"),
        RepeatMode.RepeatAll => L("RepeatTooltipAll"),
        RepeatMode.RepeatOne => L("RepeatTooltipOne"),
        _ => ""
    };

    private bool _shuffle;
    public bool Shuffle
    {
        get => _shuffle;
        set
        {
            if (!Set(ref _shuffle, value)) return;
            Settings.Shuffle = value;
            Raise(nameof(ShuffleTooltip));
            Services.AppLog.Info($"Shuffle set -> {value}");
        }
    }
    public string ShuffleTooltip => _shuffle
        ? L("ShuffleOn")
        : L("ShuffleOff");

    // ============================================================
    // commands
    // ============================================================

    public RelayCommand PlayPauseCommand { get; }
    public RelayCommand NextCommand { get; }
    public RelayCommand PrevCommand { get; }
    public RelayCommand OpenCommand { get; }
    public RelayCommand MuteCommand { get; }
    public RelayCommand FullscreenCommand { get; }
    public RelayCommand ExitFullscreenCommand { get; }
    public RelayCommand ScreenshotCommand { get; }
    public RelayCommand AlwaysOnTopCommand { get; }
    public RelayCommand ToggleRecentCommand { get; }
    public RelayCommand TogglePlaylistCommand { get; }
    public RelayCommand SetPlaylistSortCommand { get; }
    public RelayCommand CycleRepeatCommand { get; }
    public RelayCommand SetRepeatNoneCommand { get; }
    public RelayCommand SetRepeatAllCommand  { get; }
    public RelayCommand SetRepeatOneCommand  { get; }
    public RelayCommand ToggleShuffleCommand { get; }
    public RelayCommand Seek5ForwardCommand { get; }
    public RelayCommand Seek5BackwardCommand { get; }
    public RelayCommand Seek30ForwardCommand { get; }
    public RelayCommand Seek30BackwardCommand { get; }
    public RelayCommand VolumeUpCommand { get; }
    public RelayCommand VolumeDownCommand { get; }
    public RelayCommand FrameStepCommand { get; }
    public RelayCommand FrameBackCommand { get; }
    public RelayCommand IncreaseSpeedCommand { get; }
    public RelayCommand DecreaseSpeedCommand { get; }
    public RelayCommand ResetSpeedCommand { get; }
    public RelayCommand SetSpeedCommand { get; }
    public RelayCommand SetTrimInCommand { get; }
    public RelayCommand SetTrimOutCommand { get; }
    public RelayCommand ClearTrimCommand { get; }
    public RelayCommand ExecuteTrimCommand { get; }
    public RelayCommand ExtractAudioOnlyCommand { get; }
    public RelayCommand ExtractVideoOnlyCommand { get; }
    public RelayCommand ToggleTrimModeCommand { get; }
    public RelayCommand CancelTrimModeCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    // 편집 모드 — 가위 버튼 두 번 누르기 사이의 상태. SeekBar 위 IN/OUT 핸들 드래그.
    private bool _isTrimMode;
    public bool IsTrimMode
    {
        get => _isTrimMode;
        set
        {
            if (!Set(ref _isTrimMode, value)) return;
            NextCommand.RaiseCanExecuteChanged();
            PrevCommand.RaiseCanExecuteChanged();
        }
    }

    // ─── Trim state ────────────────────────────────────────────────────
    // IN/OUT 지점(초). null = 미설정. 둘 다 설정되고 OUT>IN이면 Execute 가능.
    private double? _trimInSec;
    public double? TrimInSec
    {
        get => _trimInSec;
        set
        {
            if (!Set(ref _trimInSec, value)) return;
            Raise(nameof(TrimRangeDisplay)); Raise(nameof(HasTrimRange));
            if (IsTrimMode) ApplyTrimLoop();
        }
    }
    private double? _trimOutSec;
    public double? TrimOutSec
    {
        get => _trimOutSec;
        set
        {
            if (!Set(ref _trimOutSec, value)) return;
            Raise(nameof(TrimRangeDisplay)); Raise(nameof(HasTrimRange));
            if (IsTrimMode) ApplyTrimLoop();
        }
    }

    /// <summary>편집 모드 진입 / IN-OUT 변경 시 mpv에 ab-loop 적용.
    /// mpv가 자동으로 a~b 구간 재생 후 a로 점프 → 사용자가 그 구간만 미리듣기.</summary>
    private void ApplyTrimLoop()
    {
        if (!HasTrimRange)
        {
            _ = _ipc.ClearAbLoop();
            return;
        }
        var inS = _trimInSec!.Value;
        var outS = _trimOutSec!.Value;
        _ = _ipc.SetAbLoop(inS, outS);
        // IN 핸들 드래그 중에는 드래그가 던지는 live seek가 위치를 맡는다 — 핸들이 움직일 때마다 seek하면 throttle을 우회한다.
        if (!Seeking && (TimePos < inS || TimePos >= outS))
            SeekTrimPreviewToIn();
    }
    public bool HasTrimRange =>
        _trimInSec is double i && _trimOutSec is double o && o > i;
    public string TrimRangeDisplay => HasTrimRange
        ? $"{Helpers.TimeFormat.Seconds(_trimInSec!.Value)} → {Helpers.TimeFormat.Seconds(_trimOutSec!.Value)}"
        : "";

    private bool _trimBusy;
    // 버튼 IsEnabled — HasTrimRange는 검사 안 함 (disabled되면 클릭 시 toast 안내 못 함).
    // 사용자가 가위 버튼 그냥 누르면 ExecuteTrimAsync 안에서 "IN/OUT 먼저" 안내 toast.
    private bool CanExecuteTrim() => CanExecuteTrimOutput(TrimOutputMode.Clip);

    private bool CanExecuteTrimOutput(TrimOutputMode outputMode)
    {
        if (_trimBusy || CurrentMedia is null || CurrentMedia.Kind == MediaKind.Image)
            return false;
        return outputMode != TrimOutputMode.VideoOnly || CurrentMedia.Kind == MediaKind.Video;
    }

    private void RaiseTrimExportCommands()
    {
        ExecuteTrimCommand.RaiseCanExecuteChanged();
        ExtractAudioOnlyCommand.RaiseCanExecuteChanged();
        ExtractVideoOnlyCommand.RaiseCanExecuteChanged();
    }

    private void ExitTrimModeAfterSave()
    {
        IsTrimMode = false;
        TrimInSec = null;
        TrimOutSec = null;
        _ = _ipc.ClearAbLoop();
    }

    private void SeekTrimPreviewToIn()
    {
        if (!HasTrimRange) return;
        var inS = _trimInSec!.Value;
        TimePos = inS;
        SeekAbsoluteTo(inS);
    }

    // 내보내기가 화면과 설치된 런타임에 닿는 두 곳.
    internal Func<string?> FfmpegLocator { get; set; } = Services.TrimService.FindFfmpeg;
    internal Func<Microsoft.Win32.SaveFileDialog, string?> PickTrimOutput { get; set; }
        = dialog => dialog.ShowDialog() == true ? dialog.FileName : null;
    private CancellationTokenSource? _exportCts;

    // 창을 닫아서 멈춘 것은 알리지 않는다.
    private void ReportExportCanceled()
    {
        if (!_lifetimeCts.IsCancellationRequested) Toast?.Invoke(L("TrimOperationCanceled"));
    }

    private async Task ExecuteTrimAsync(TrimOutputMode outputMode)
    {
        if (_trimBusy) return;
        if (CurrentMedia is null)
        { Toast?.Invoke(L("NoPlayingMedia")); return; }
        if (CurrentMedia.Kind == MediaKind.Image)
        { Toast?.Invoke(L("ImageCannotTrim")); return; }
        if (outputMode == TrimOutputMode.VideoOnly && CurrentMedia.Kind != MediaKind.Video)
        { Toast?.Invoke(L("VideoOnlyNeedsVideo")); return; }
        if (!HasTrimRange)
        { Toast?.Invoke(L("TrimNeedInOut")); return; }

        var media = CurrentMedia;
        var src = media.FullPath;
        var inS = _trimInSec!.Value;
        var outS = _trimOutSec!.Value;
        _trimBusy = true;
        RaiseTrimExportCommands();
        using var export = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _exportCts = export;
        try
        {
            // ffmpeg 확인은 백그라운드에서 돌기 때문에 그 사이 창이 닫혔을 수 있다. 닫힌 뒤 대화상자를 띄우지 않는다.
            var ffmpeg = await Task.Run(FfmpegLocator).ConfigureAwait(true);
            if (export.IsCancellationRequested) { ReportExportCanceled(); return; }
            if (ffmpeg is null)
            {
                Toast?.Invoke(L("FfmpegPreparing"));
                var prepared = await Services.RuntimeDependencyService
                    .EnsureFfmpegAsync(UpdateFfmpegPrepareStatus, export.Token)
                    .ConfigureAwait(true);
                if (export.IsCancellationRequested) { ReportExportCanceled(); return; }
                ffmpeg = prepared.Success
                    ? await Task.Run(FfmpegLocator).ConfigureAwait(true)
                    : null;
                if (export.IsCancellationRequested) { ReportExportCanceled(); return; }
                if (ffmpeg is null)
                {
                    Toast?.Invoke(LF("FfmpegPrepareFailed", prepared.Error));
                    return;
                }
            }

            // 준비 중 다른 파일로 이동했다면 이전 파일의 trim 대화상자를 뒤늦게 열지 않는다.
            if (!ReferenceEquals(CurrentMedia, media) ||
                _trimInSec != inS || _trimOutSec != outS)
                return;

            var srcDir = System.IO.Path.GetDirectoryName(src) ?? Environment.CurrentDirectory;
            var srcName = System.IO.Path.GetFileNameWithoutExtension(src);
            var srcExt = System.IO.Path.GetExtension(src);
            string outputExt;
            try
            {
                outputExt = outputMode == TrimOutputMode.AudioOnly
                    ? await Services.TrimService.RecommendAudioExtensionAsync(src, export.Token)
                        .ConfigureAwait(true)
                    : srcExt;
            }
            catch (OperationCanceledException)
            {
                ReportExportCanceled();
                return;
            }

            if (export.IsCancellationRequested) { ReportExportCanceled(); return; }
            if (!ReferenceEquals(CurrentMedia, media) ||
                _trimInSec != inS || _trimOutSec != outS)
                return;

            var suffix = outputMode switch
            {
                TrimOutputMode.AudioOnly => "audio",
                TrimOutputMode.VideoOnly => "video",
                _ => "clip"
            };
            var defaultName = $"{srcName}_{suffix}{outputExt}";
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = L(DialogTitleKey(outputMode)),
                FileName = defaultName,
                InitialDirectory = srcDir,
                Filter = outputMode == TrimOutputMode.AudioOnly
                    ? LF("AudioOutputFilter", outputExt)
                    : LF("SameFormatFilter", outputExt),
                AddExtension = true,
                DefaultExt = outputExt,
                OverwritePrompt = true,
            };
            if (PickTrimOutput(dlg) is not { } destination)
                return;

            Toast?.Invoke(L(InProgressKey(outputMode)));
            var res = await Services.TrimService.TrimAsync(
                FfmpegLocator, src, inS, outS, destination, outputMode, export.Token).ConfigureAwait(true);
            if (_lifetimeCts.IsCancellationRequested) return;
            if (res.Success && res.OutputPath is not null)
            {
                var name = System.IO.Path.GetFileName(res.OutputPath);
                Toast?.Invoke(LF(SavedKey(outputMode), name));
                Services.AppLog.Info($"Trim[{outputMode}] saved: {res.OutputPath}");
                // 내보낸 그 구간만 지운다. 그 사이 다시 잡은 구간이나 다른 파일의 구간은 남긴다.
                if (ReferenceEquals(CurrentMedia, media) && _trimInSec == inS && _trimOutSec == outS)
                    ExitTrimModeAfterSave();
            }
            else if (export.IsCancellationRequested)
            {
                ReportExportCanceled();
            }
            else
            {
                Toast?.Invoke(LF(FailedKey(outputMode), res.Error));
            }
        }
        finally
        {
            _exportCts = null;
            _trimBusy = false;
            RaiseTrimExportCommands();
        }
    }

    private void UpdateFfmpegPrepareStatus(string line)
    {
        var lower = line.ToLowerInvariant();
        var key = lower.Contains("downloading")
            ? "FfmpegDownloading"
            : lower.Contains("extracting")
                ? "FfmpegInstalling"
                : lower.Contains("already at") || lower.Contains("done")
                    ? "FfmpegReady"
                    : null;
        if (key is not null) OnUi(() => Toast?.Invoke(L(key)));
    }

    private static string DialogTitleKey(TrimOutputMode outputMode) => outputMode switch
    {
        TrimOutputMode.AudioOnly => "ExtractAudioSaveDialogTitle",
        TrimOutputMode.VideoOnly => "ExtractVideoSaveDialogTitle",
        _ => "TrimSaveDialogTitle"
    };

    private static string InProgressKey(TrimOutputMode outputMode) => outputMode switch
    {
        TrimOutputMode.AudioOnly => "ExtractAudioInProgress",
        TrimOutputMode.VideoOnly => "ExtractVideoInProgress",
        _ => "TrimInProgress"
    };

    private static string SavedKey(TrimOutputMode outputMode) => outputMode switch
    {
        TrimOutputMode.AudioOnly => "ExtractAudioSaved",
        TrimOutputMode.VideoOnly => "ExtractVideoSaved",
        _ => "TrimSaved"
    };

    private static string FailedKey(TrimOutputMode outputMode) => outputMode switch
    {
        TrimOutputMode.AudioOnly => "ExtractAudioFailed",
        TrimOutputMode.VideoOnly => "ExtractVideoFailed",
        _ => "TrimFailed"
    };
    public RelayCommand ApplyUpdateCommand { get; }
    public RelayCommand CycleSubtitleCommand { get; }
    public RelayCommand ToggleSubtitleVisibilityCommand { get; }
    public RelayCommand CycleAudioCommand { get; }

    private void TogglePlayPause()
    {
        _pendingPlaylistEndReason = null;
        if (State == PlayerState.Failed &&
            FailureKind == PlayerFailureKind.Backend)
        {
            return;
        }
        if (CurrentMedia is null) { OpenDialog(); return; }
        if (!PlayerFailurePolicy.CanStartMediaPlayback(
                State,
                FailureKind,
                _ipc.IsConnected))
        {
            SetLocalizedFailure(PlayerFailureKind.Backend, "MpvDisconnectedRestart");
            return;
        }
        if (CurrentMedia.Kind == MediaKind.Image) return; // 이미지는 토글 무의미

        // 영상 끝나서 멈춘 상태 → 처음부터 다시 재생 (사용자가 Space 누른 의도)
        if (IsAtEnd)
        {
            SeekAbsoluteTo(0);
            return;
        }

        // 재생 실패 상태에서 Space → 같은 파일 다시 시도
        if (State == PlayerState.Failed)
        {
            PlayMedia(CurrentMedia);
            return;
        }

        _ = _ipc.SetPause(!IsPaused);
    }

    private void OpenDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L("OpenMediaDialogTitle"),
            CheckFileExists = true,
            Multiselect = false,
            Filter = BuildFileFilter(),
            InitialDirectory = Settings.LastOpenedFolder ?? ""
        };
        if (dlg.ShowDialog() == true)
            OpenPath(dlg.FileName);
    }

    private void OpenFolderDialog()
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = L("OpenMediaFolderDialogTitle"),
                InitialDirectory = Settings.LastOpenedFolder ?? ""
            };
            if (dlg.ShowDialog() != true) return;
            OpenFirstPlayableFolder(new[] { dlg.FolderName });
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("OpenFolderDialog", ex);
            Toast?.Invoke(LF("OpenFolderFailed", ex.Message));
        }
    }

    private static string BuildFileFilter()
    {
        var all = MediaKindExtensions.AllSupportedExtensions()
            .Select(e => "*" + e).Distinct().OrderBy(s => s);
        var allJoined = string.Join(";", all);
        return LF("AllSupportedMediaFilter", allJoined);
    }

    // ============================================================
    // open / playlist
    // ============================================================

    public void OpenPath(string path)
    {
        StartOpenPath(path, subtitles: null);
    }

    // 드롭·대화상자·다른 실행·명령줄이 같은 자리를 써서 마지막 요청 하나만 남는다.
    private Action? _queuedOpen;
    private int _userChoiceRevision;

    /// <summary>재생 엔진을 준비·연결하는 동안 켠다. 그 사이의 열기 요청은 보관한다.</summary>
    internal bool IsEngineStarting { get; set; }

    internal void QueueOpen(string path)
    {
        BeginUserChoice();
        _queuedOpen = () => OpenPath(path);
    }

    /// <summary>엔진 연결에 성공하면 호출한다. 남은 엔진 실패 화면을 걷고, 보던 파일과 보관한 요청을 연다.</summary>
    internal void CompleteEngineStart(MediaItem? resume = null)
    {
        IsEngineStarting = false;
        var request = _queuedOpen;
        _queuedOpen = null;
        if (FailureKind == PlayerFailureKind.Backend)
        {
            StatusMessage = "";
            State = PlayerState.Loading;
        }
        // 보던 파일을 먼저 잇고 그 위에 새 요청을 연다. 요청이 거절되거나 빈 폴더여도 보던 것이 재생된다.
        if (resume is not null) StartMedia(resume, startAtSec: null);
        if (request is not null) request();
        else LeavePreparingScreen();
    }

    // 새 선택은 늦게 끝나는 폴더 열기와 보관해 둔 요청을 대신한다.
    private void BeginUserChoice()
    {
        _userChoiceRevision++;
        _queuedOpen = null;
    }

    private bool HasPlayableMedia =>
        CurrentMedia is not null && _ipc.IsConnected && !IsAtEnd &&
        State is PlayerState.Playing or PlayerState.Paused or PlayerState.Ready or PlayerState.Loading;

    // 재생 중인 것이 있으면 화면과 소리를 그대로 두고 이유만 알린다.
    private void RejectOpen(string key, string detail)
    {
        if (HasPlayableMedia)
        {
            Toast?.Invoke(LF(key, detail));
            return;
        }
        CancelPendingPlaylist();
        Interlocked.Increment(ref _openRequestRevision);
        SetLocalizedFailure(PlayerFailureKind.Media, key, detail);
    }

    private void StartOpenPath(string path, IReadOnlyList<string>? subtitles)
    {
        Services.AppLog.Info($"OpenPath: '{path}' state={State} ipcConn={_ipc.IsConnected}");
        if (string.IsNullOrWhiteSpace(path)) { Services.AppLog.Warn("OpenPath: empty path"); return; }
        BeginUserChoice();
        try { path = Path.GetFullPath(path); } catch { /* 아래 validation에서 안전하게 거절 */ }
        if (IsEngineStarting)
        {
            _queuedOpen = () => StartOpenPath(path, subtitles);
            return;
        }
        if (!File.Exists(path))
        {
            if (RecentPathService.IsConfirmedMissing(path))
                RemoveRecent(path, save: true);
            RejectOpen("FileNotFound", path);
            return;
        }
        if (!MediaKindExtensions.IsSupported(path))
        {
            RejectOpen("UnsupportedFormat", Path.GetExtension(path));
            return;
        }
        CancelPendingPlaylist();
        var requestRevision = Interlocked.Increment(ref _openRequestRevision);
        if (!_ipc.IsConnected)
        {
            _queuedOpen = () => StartOpenPath(path, subtitles);
            SetLocalizedFailure(PlayerFailureKind.Backend, "MpvDisconnectedRestart");
            return;
        }

        var sortMode = PlaylistSort;
        var media = new MediaItem(path);
        var loadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _playlistLoadCts = loadCts;
        _pendingPlaylistMedia = media;
        _pendingPlaylistRevision = requestRevision;

        // The selected file is independent of how long its siblings take to enumerate.
        // Reconciliation below only replaces the list: never reload this seed or subtitles.
        CompletePreparedOpen(path, new[] { media }, sortMode, requestRevision, subtitles);
        _ = BuildAndOpenPathAsync(path, sortMode, requestRevision, media, loadCts);
    }

    private async Task BuildAndOpenPathAsync(
        string path,
        PlaylistSortMode sortMode,
        int requestRevision,
        MediaItem seed,
        CancellationTokenSource loadCts)
    {
        try
        {
            var token = loadCts.Token;
            IReadOnlyList<MediaItem> items = await Task.Run(
                () => _playlistSvc.BuildFromFile(path, sortMode, token), token);
            // A sort selection while enumeration is pending must not reopen the video.
            while (!token.IsCancellationRequested && PlaylistSort != sortMode)
            {
                sortMode = PlaylistSort;
                items = await Task.Run(() => _playlistSvc.SortItems(items, sortMode), token);
            }
            if (token.IsCancellationRequested || requestRevision != _openRequestRevision ||
                !ReferenceEquals(_pendingPlaylistMedia, seed) || !ReferenceEquals(CurrentMedia, seed))
                return;

            var reconciled = items.Select(item => PathsEqual(item.FullPath, seed.FullPath) ? seed : item).ToList();
            if (!reconciled.Contains(seed)) reconciled.Add(seed);
            Playlist = new ObservableCollection<MediaItem>(reconciled);
            Interlocked.Increment(ref _playlistRevision);
            var endReason = _pendingPlaylistEndReason;
            _pendingPlaylistMedia = null;
            _pendingPlaylistEndReason = null;
            RaisePlaylistNavigation();
            PlaylistOrderChanged?.Invoke();
            if (endReason is not null && !IsPaused && State != PlayerState.Failed)
                OnEndFile(endReason);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (loadCts.IsCancellationRequested) return;
            Services.AppLog.Error("Playlist build failed", ex);
            if (requestRevision == _openRequestRevision)
            {
                // The selected media can still play even when folder enumeration fails.
                CancelPendingPlaylist();
                Toast?.Invoke(LF("OpenFolderFailed", ex.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_playlistLoadCts, loadCts)) _playlistLoadCts = null;
            loadCts.Dispose();
        }
    }

    private void CancelPendingPlaylist()
    {
        _playlistLoadCts?.Cancel(); // The owning async operation disposes its CTS.
        _playlistLoadCts = null;
        _pendingPlaylistMedia = null;
        if (_pendingPlaylistEndReason is null) return;
        // 목록을 기다리던 자동 다음 곡이 사라졌으니, 이미 끝난 파일은 끝난 상태로 둔다.
        _pendingPlaylistEndReason = null;
        EnterEndedState();
    }

    private void RaisePlaylistNavigation()
    {
        Raise(nameof(CurrentIndex));
        Raise(nameof(HasNext));
        Raise(nameof(HasPrev));
        NextCommand.RaiseCanExecuteChanged();
        PrevCommand.RaiseCanExecuteChanged();
    }

    private void OpenFirstPlayableFolder(
        IReadOnlyList<string> directories,
        IReadOnlyList<string>? subtitles = null)
    {
        var validDirectories = directories
            .Where(Directory.Exists)
            .Select(path =>
            {
                try { return Path.GetFullPath(path); }
                catch { return path; }
            })
            .ToArray();
        if (validDirectories.Length == 0)
        {
            // 엔진을 기다리는 사이 폴더가 사라졌다(드라이브 분리 등).
            Toast?.Invoke(L("NoPlayableMediaInFolder"));
            LeavePreparingScreen();
            return;
        }

        BeginUserChoice();
        if (IsEngineStarting)
        {
            _queuedOpen = () => OpenFirstPlayableFolder(validDirectories, subtitles);
            return;
        }
        CancelPendingPlaylist();
        var requestRevision = Interlocked.Increment(ref _openRequestRevision);
        var sortMode = PlaylistSort;
        FolderOpen = BuildAndOpenFirstFolderAsync(
            validDirectories,
            sortMode,
            requestRevision,
            subtitles);
    }

    /// <summary>마지막 폴더 열기. 끝나면 결과 반영이 UI 대기열에 올라가 있다.</summary>
    internal Task FolderOpen { get; private set; } = Task.CompletedTask;

    // 열 것이 없으면 준비 화면에 머물지 않는다.
    private void LeavePreparingScreen()
    {
        if (!IsFirstRunPreparing) return;
        StatusMessage = "";
        State = PlayerState.NoFile;
    }

    private async Task BuildAndOpenFirstFolderAsync(
        IReadOnlyList<string> directories,
        PlaylistSortMode sortMode,
        int requestRevision,
        IReadOnlyList<string>? subtitles)
    {
        PlaylistBuildResult? result;
        var userChoice = _userChoiceRevision;
        try
        {
            result = await Task.Run(() =>
            {
                foreach (var directory in directories)
                {
                    var candidate = _playlistSvc.BuildFromDirectory(directory, sortMode);
                    if (candidate is not null) return candidate;
                }
                return null;
            }, _lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (_lifetimeCts.IsCancellationRequested) return;
            Services.AppLog.Error("Folder playlist build failed", ex);
            OnUi(() =>
            {
                if (_lifetimeCts.IsCancellationRequested) return;
                if (requestRevision != Volatile.Read(ref _openRequestRevision) ||
                    userChoice != _userChoiceRevision) return;
                Toast?.Invoke(LF("OpenFolderFailed", ex.Message));
                LeavePreparingScreen();
            });
            return;
        }

        if (_lifetimeCts.IsCancellationRequested) return;
        // 금방 끝난 폴더도 지금 처리 중인 입력 뒤에 반영한다. 그 입력에서 고른 것이 더 새 선택이다.
        _ = _ui.BeginInvoke(() =>
        {
            if (_lifetimeCts.IsCancellationRequested) return;
            if (requestRevision != Volatile.Read(ref _openRequestRevision) ||
                userChoice != _userChoiceRevision) return;
            if (PlaylistSort != sortMode)
            {
                OpenFirstPlayableFolder(directories, subtitles);
                return;
            }
            if (result is null)
            {
                Toast?.Invoke(L("NoPlayableMediaInFolder"));
                LeavePreparingScreen();
                return;
            }

            CompletePreparedOpen(
                result.SeedPath,
                result.Items,
                sortMode,
                requestRevision,
                subtitles);
        });
    }

    private void CompletePreparedOpen(
        string path,
        IReadOnlyList<MediaItem> items,
        PlaylistSortMode sortMode,
        int requestRevision,
        IReadOnlyList<string>? subtitles)
    {
        if (_lifetimeCts.IsCancellationRequested) return;
        if (requestRevision != Volatile.Read(ref _openRequestRevision)) return;
        // 폴더를 읽는 사이 엔진을 다시 연결하기 시작했으면 준비가 끝난 뒤 연다.
        if (IsEngineStarting)
        {
            _queuedOpen = () => CompletePreparedOpen(path, items, sortMode, requestRevision, subtitles);
            return;
        }
        if (PlaylistSort != sortMode)
        {
            StartOpenPath(path, subtitles);
            return;
        }
        if (!File.Exists(path))
        {
            if (RecentPathService.IsConfirmedMissing(path))
                RemoveRecent(path, save: true);
            RejectOpen("FileNotFound", path);
            return;
        }
        if (!_ipc.IsConnected)
        {
            _queuedOpen = () => CompletePreparedOpen(path, items, sortMode, requestRevision, subtitles);
            SetLocalizedFailure(PlayerFailureKind.Backend, "MpvDisconnectedRestart");
            return;
        }

        var folder = Path.GetDirectoryName(path);
        Settings.LastOpenedFolder = folder;
        TouchRecent(path);
        Playlist = new ObservableCollection<MediaItem>(items);
        Interlocked.Increment(ref _playlistRevision);
        var media = Playlist.FirstOrDefault(m =>
            string.Equals(m.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (media is null && Playlist.Count > 0) media = Playlist[0];

        FolderDisplay = folder ?? "";
        StartMedia(media, startAtSec: null);
        if (subtitles is not null)
        {
            foreach (var subtitle in subtitles)
                _ = _ipc.LoadSubtitle(subtitle);
        }
    }

    private async Task SetPlaylistSortAsync(PlaylistSortMode sortMode)
    {
        if (!Enum.IsDefined(sortMode)) return;

        // 현재 모드 재선택도 먼저 request revision을 올린다. 느린 날짜 정렬 중 사용자가
        // 원래 모드를 다시 누르면 진행 중 결과를 확실히 폐기할 수 있다.
        var requestRevision = Interlocked.Increment(ref _playlistSortRequestRevision);
        if (_playlistSort == sortMode) return;

        // 날짜 metadata는 느린 외장/네트워크 폴더에서 UI를 막을 수 있으므로 worker에서 읽는다.
        // 정렬 결과는 기존 MediaItem 객체를 그대로 담은 새 collection으로 한 번에 교체해
        // 현재 영상 재로드와 항목별 collection animation/layout churn을 모두 피한다.
        var items = Playlist.ToArray();
        var playlistRevision = Volatile.Read(ref _playlistRevision);

        IReadOnlyList<MediaItem> ordered;
        try
        {
            ordered = await Task.Run(
                () => _playlistSvc.SortItems(items, sortMode),
                _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_lifetimeCts.IsCancellationRequested ||
            requestRevision != Volatile.Read(ref _playlistSortRequestRevision))
        {
            return;
        }
        if (playlistRevision != Volatile.Read(ref _playlistRevision))
        {
            // 파일 열기가 먼저 끝나 목록이 교체됐으면 사용자의 마지막 정렬 선택을
            // 새 목록에 다시 적용한다. 오래된 목록의 결과를 덮어쓰지는 않는다.
            _ = SetPlaylistSortAsync(sortMode);
            return;
        }

        if (!items.SequenceEqual(ordered))
        {
            Playlist = new ObservableCollection<MediaItem>(ordered);
            Interlocked.Increment(ref _playlistRevision);
        }

        // 목록, 버튼 표시, 저장값, 다음/이전 계약을 한 UI turn에서 함께 전환한다.
        _playlistSort = sortMode;
        Settings.PlaylistSort = sortMode;
        Raise(nameof(PlaylistSort));
        Raise(nameof(PlaylistSortDisplay));
        Raise(nameof(CurrentIndex));
        Raise(nameof(HasNext));
        Raise(nameof(HasPrev));
        NextCommand.RaiseCanExecuteChanged();
        PrevCommand.RaiseCanExecuteChanged();
        SchedulePlaylistSortSave();

        PlaylistOrderChanged?.Invoke();
    }

    private void SchedulePlaylistSortSave()
    {
        if (_playlistSortSaveOperation?.Status ==
            System.Windows.Threading.DispatcherOperationStatus.Pending)
        {
            return;
        }

        var lifetimeToken = _lifetimeCts.Token;
        _playlistSortSaveOperation = _ui.BeginInvoke(new Action(() =>
        {
            _playlistSortSaveOperation = null;
            if (!lifetimeToken.IsCancellationRequested)
                SaveSettingsNow();
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>사용자가 고른 항목을 재생한다(재생목록·이전/다음).</summary>
    public void PlayMedia(MediaItem? media)
    {
        if (media is null) return;
        BeginUserChoice();
        if (IsEngineStarting)
        {
            _queuedOpen = () => PlayMedia(media);
            return;
        }
        StartMedia(media, startAtSec: null);
    }

    private void StartMedia(MediaItem? media, double? startAtSec)
    {
        Services.AppLog.Info($"PlayMedia: {media?.FileName ?? "(null)"}");
        if (media is null) return;
        _pendingPlaylistEndReason = null;
        if (_pendingPlaylistMedia is not null && !ReferenceEquals(media, _pendingPlaylistMedia))
            CancelPendingPlaylist();
        if (!PlayerFailurePolicy.CanStartMediaPlayback(
                State,
                FailureKind,
                _ipc.IsConnected))
        {
            if (State != PlayerState.Failed ||
                FailureKind != PlayerFailureKind.Backend)
            {
                SetLocalizedFailure(PlayerFailureKind.Backend, "MpvDisconnectedRestart");
            }
            return;
        }
        var mediaChanged = !ReferenceEquals(CurrentMedia, media);
        if (mediaChanged) ResetPerMediaState();
        if (CurrentMedia is { } previousMedia) previousMedia.IsPlaying = false;
        media.IsPlaying = true;
        media.HasError = false;
        media.ErrorMessage = null;
        CurrentMedia = media;
        FileNameDisplay = media.FileName;
        // 로딩 중에 파일을 넘기면 느린 로딩의 지연을 새 파일부터 다시 잰다.
        if (State == PlayerState.Loading) WatchSlowLoad();
        else State = PlayerState.Loading;
        SetLocalizedStatus("LoadingStatus");
        IsAtEnd = false;
        // 편집 중 같은 파일을 다시 올리면(엔진 재시작) 새 mpv에도 구간 반복을 걸고 IN에서 시작한다.
        _pendingStartSec = startAtSec ?? (IsTrimMode && HasTrimRange ? _trimInSec : null);
        // MP3 exact seek이 13~38ms의 엉뚱한 오디오로 시작하는 것을 막는다 (ao=pcm 캡처로 실측).
        // 영상은 키프레임 직후 seek마다 GOP 전체를 다시 디코딩해 느려지므로 0으로 둔다.
        _ = _ipc.SendAsync("set_property", "hr-seek-demuxer-offset", media.Kind == MediaKind.Audio ? 0.25 : 0.0);
        _ = _ipc.LoadFile(media.FullPath);
        _ = _ipc.SetPause(false);
        // mpv는 loop-file을 file 간에 유지. 새 파일 로드마다 우리 Repeat 모드와 강제 sync.
        _ = SyncLoopFileToMpv();
        ApplyVisualizer(media.Kind);

        if (_isPaused) IsPaused = false;
        NextCommand.RaiseCanExecuteChanged();
        PrevCommand.RaiseCanExecuteChanged();
    }

    private void ResetPerMediaState()
    {
        IsTrimMode = false;
        TrimInSec = null;
        TrimOutSec = null;
        _ = _ipc.ClearAbLoop();
        TimePos = 0;
        Duration = 0;
        Seeking = false;
        IsAtEnd = false;
        _activeMpvPath = null;
        _pendingStartSec = null;
    }

    private void ApplyVisualizer(MediaKind kind)
    {
        // mpv 비주얼라이저는 사용자 환경에서 안정성/시각 둘 다 별로 — 빼고 WPF 오버레이로 처리.
        // audio 파일은 mpv에서 video 출력 없이 재생, 우리 영상 host는 Hidden, 그 자리에 음표 아이콘.
        _ = _ipc.SendAsync("set_property", "lavfi-complex", "");
    }

    private void Next()
    {
        if (CurrentMedia is null) return;
        var target = NextOfSameKind() ??
                     (Repeat == RepeatMode.RepeatAll ? FirstOfSameKind() : null);
        if (target is not null && target != CurrentMedia) PlayMedia(target);
    }

    private void Prev()
    {
        if (CurrentMedia is null) return;
        var target = PrevOfSameKind() ??
                     (Repeat == RepeatMode.RepeatAll ? LastOfSameKind() : null);
        if (target is not null && target != CurrentMedia) PlayMedia(target);
    }

    public void SeekBy(double delta)
    {
        if (CurrentMedia is null || CurrentMedia.Kind == MediaKind.Image) return;
        // 끝 너머로는 갈 곳이 없다. 아무 일도 하지 않으니 보류 중인 자동 다음 곡도 취소하지 않는다.
        if (IsAtEnd && delta >= 0) return;
        _pendingPlaylistEndReason = null;
        // EOF 상태에서 ← 누르면: 끝에서 delta초 뒤로 + 자동 재생.
        if (IsAtEnd)
        {
            SeekAbsoluteTo(Math.Max(0, Duration + delta));
            return;
        }
        if (_pendingStartSec is { } pendingStart)
        {
            var reloadTarget = pendingStart + delta;
            if (Duration > 0) reloadTarget = Math.Min(reloadTarget, Duration);
            SeekAbsoluteTo(Math.Max(0, reloadTarget));
            return;
        }
        // 편집 모드 미리듣기 구간을 벗어나는 seek는 구간 시작(IN)으로 보낸다.
        if (IsTrimMode && HasTrimRange)
        {
            var target = TimePos + delta;
            if (target < _trimInSec!.Value || target >= _trimOutSec!.Value)
            {
                SeekTrimPreviewToIn();
                return;
            }
        }
        _ = _ipc.SeekRelative(delta);
    }

    private async void TakeScreenshot()
    {
        Services.AppLog.Info($"TakeScreenshot invoked: media={CurrentMedia?.FileName ?? "(null)"} ipc={_ipc.IsConnected}");
        if (CurrentMedia is null)
        {
            Toast?.Invoke(L("NoScreenshotWithoutMedia"));
            return;
        }
        if (!_ipc.IsConnected)
        {
            Toast?.Invoke(L("MpvDisconnectedToast"));
            return;
        }
        if (CurrentMedia.Kind == MediaKind.Audio)
        {
            Toast?.Invoke(L("AudioCannotScreenshot"));
            return;
        }
        string? reservedPath = null;
        try
        {
            // 사용자 지정 폴더 우선, 없으면 기본 Pictures\Deno Video Player\
            var dir = !string.IsNullOrWhiteSpace(Settings.ScreenshotFolder)
                ? Settings.ScreenshotFolder
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    "Deno Video Player");
            Directory.CreateDirectory(dir);
            // 밀리초와 process-local 예약을 함께 사용해 빠른 연속 캡처도 서로 다른 파일로 보존한다.
            var path = ScreenshotPathService.ReserveUniquePngPath(
                dir,
                CurrentMedia.FileName,
                DateTime.Now);
            reservedPath = path;
            Services.AppLog.Info($"Screenshot -> {path}");
            // mpv 응답 받아서 실패면 정확히 알림. 성공이면 실제 파일 생성도 확인.
            var ok = await _ipc.ScreenshotChecked(path).ConfigureAwait(false);
            OnUi(() =>
            {
                if (ok && File.Exists(path))
                    Toast?.Invoke(LF("ScreenshotSaved", Path.GetFileName(path)));
                else
                    Toast?.Invoke(L("ScreenshotNoResponse"));
            });
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Screenshot", ex);
            OnUi(() => Toast?.Invoke(LF("ScreenshotFailed", ex.Message)));
        }
        finally
        {
            ScreenshotPathService.ReleaseReservation(reservedPath);
        }
    }

    // ============================================================
    // mpv events
    // ============================================================

    private bool _seeking;
    public bool Seeking { get => _seeking; set => Set(ref _seeking, value); }

    /// <summary>mpv 'eof-reached' = true. EOF 멈춤 상태에서 다음 액션 처리에 사용.</summary>
    private bool _isAtEnd;
    public bool IsAtEnd
    {
        get => _isAtEnd;
        set
        {
            if (!Set(ref _isAtEnd, value)) return;
            Raise(nameof(AudioStatus));
            Raise(nameof(ShowsPlayIcon));
        }
    }

    private int _seekRevision;
    // 한 번의 seek 제스처 동안 mpv로 이미 보낸 마지막 절대 위치. 같은 위치를 다시 보내 오디오를 또 끊지 않는다.
    private double? _seekSentSec;
    // mpv가 EOF에서 파일을 내렸을 때 다시 loadfile한 뒤 file-loaded에서 적용할 시작 위치.
    private double? _pendingStartSec;

    // 드래그가 시작된 파일. 자동으로 다음 파일로 넘어간 뒤의 위치는 새 파일에 보내지 않는다.
    private MediaItem? _seekGestureMedia;
    private bool SeekGestureLeftItsFile =>
        _seekGestureMedia is not null && !ReferenceEquals(_seekGestureMedia, CurrentMedia);

    public void BeginSeek()
    {
        _pendingPlaylistEndReason = null;
        Interlocked.Increment(ref _seekRevision);
        _seekSentSec = null;
        _seekGestureMedia = CurrentMedia;
        Seeking = true;
    }

    /// <summary>
    /// 사용자가 새 위치로 seek 확정. mpv가 seek 명령을 적용하기 직전까지 이전 위치의
    /// time-pos를 마지막으로 한 번 더 emit하는 경우가 있어, Seeking=true 상태를 짧게
    /// 더 유지해 그 stale 값이 thumb을 원래 자리로 끌어오는 'snap back'을 방지한다.
    /// 그 창 안에 도착한 실제 time-pos는 버려지므로 확정 위치를 TimePos에 직접 반영한다.
    /// </summary>
    public async void EndSeek(double seconds)
    {
        var leftItsFile = SeekGestureLeftItsFile;
        _seekGestureMedia = null;
        if (leftItsFile) return;
        _pendingPlaylistEndReason = null;
        var revision = Volatile.Read(ref _seekRevision);
        var media = CurrentMedia;
        TimePos = seconds;
        if (_seekSentSec != seconds)
            SendAbsoluteSeek(seconds);
        // mpv가 새 위치를 반영한 time-pos를 보내기 충분한 시간 동안 Seeking 유지
        try { await Task.Delay(250, _lifetimeCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        // 창 안에서 버린 time-pos가 마지막일 수 있다(일시정지 중에는 seek마다 한 번만 온다). mpv에 실제 위치를 묻는다.
        var position = await ReadTimePosAsync().ConfigureAwait(false);
        OnUi(() =>
        {
            if (revision != Volatile.Read(ref _seekRevision)) return;
            // 다시 로드하는 중의 TimePos는 아직 적용되지 않은 목표 위치다.
            if (position is { } actual && ReferenceEquals(media, CurrentMedia) &&
                _pendingStartSec is null && !IsAtEnd && State != PlayerState.Loading)
                TimePos = actual;
            Seeking = false;
        });
    }

    private async Task<double?> ReadTimePosAsync()
    {
        try
        {
            var value = await _ipc.CommandAsync("get_property", "time-pos").ConfigureAwait(false);
            return TryGetDouble(value, out var seconds) ? seconds : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            return null; // 파일이 내려갔거나 연결이 끊겼다.
        }
    }

    /// <summary>드래그 중 live preview seek. UI(TimePos)를 즉시 갱신하고 mpv에도 명령.
    /// 일시정지 상태에서는 mpv가 time-pos event를 느리게 보내거나 한 번만 보내서
    /// UI 반영이 늦음. 즉시 set으로 SeekBar Value/시간 표시가 바로 따라옴.
    /// 오디오는 seek마다 출력이 끊기므로 드래그 중에는 위치만 갱신하고 EndSeek에서 한 번만 seek한다.
    /// 편집 IN 손잡이처럼 소리로 위치를 찾는 드래그만 previewAudio로 오디오에도 seek한다.</summary>
    public void LiveSeek(double seconds, bool previewAudio = false)
    {
        if (SeekGestureLeftItsFile) return;
        _pendingPlaylistEndReason = null;
        TimePos = seconds;
        if (!previewAudio && CurrentMedia?.Kind == MediaKind.Audio) return;
        SendAbsoluteSeek(seconds);
    }

    private void SendAbsoluteSeek(double seconds)
    {
        _seekSentSec = seconds;
        SeekAbsoluteTo(seconds);
    }

    /// <summary>
    /// keep-open=no라 mpv는 EOF에서 파일을 내리고 idle로 돈다. 그 상태의 seek/play는 빈 플레이어에 가므로
    /// 현재 파일을 다시 loadfile하고, 로드가 끝난 뒤(OnFileLoaded) 그 위치로 seek한다.
    /// </summary>
    private void SeekAbsoluteTo(double seconds)
    {
        if (CurrentMedia is { } media && IsAtEnd)
        {
            TimePos = seconds;
            StartMedia(media, seconds);
            return;
        }
        if (_pendingStartSec is not null)
        {
            TimePos = seconds;
            _pendingStartSec = seconds;
            return;
        }
        _ = _ipc.SeekAbsolute(seconds);
    }

    // mpv 이벤트가 매 frame (60Hz+) 옴 → UI 스레드 dispatch 폭주를 막아 키 입력 응답성 확보
    private DateTime _lastTimePosAt;
    private JsonElement? _trailingTimePos;
    private bool _trailingTimePosScheduled;
    private readonly object _timePosGate = new();
    private string? _activeMpvPath;

    private void OnMpvPropertyChanged(string name, JsonElement? value)
    {
        // throttle을 dispatcher 진입 전에 — 큐 자체를 비움. 창 안에서 버려진 마지막 값은 창이 끝날 때 한 번 반영한다
        // (일시정지 중에는 seek 뒤 time-pos가 한 번만 오므로 첫 값만 남기면 시간 표시가 어긋난다).
        if (name == "time-pos")
        {
            var throttle = TimeSpan.FromMilliseconds(IsTrimMode && HasTrimRange ? 30 : 120);
            TimeSpan wait;
            lock (_timePosGate)
            {
                var now = DateTime.UtcNow;
                var elapsed = now - _lastTimePosAt;
                if (elapsed >= throttle)
                {
                    _lastTimePosAt = now;
                    _trailingTimePos = null;
                    wait = TimeSpan.Zero;
                }
                else
                {
                    _trailingTimePos = value;
                    if (_trailingTimePosScheduled) return;
                    _trailingTimePosScheduled = true;
                    wait = throttle - elapsed;
                }
            }
            if (wait > TimeSpan.Zero)
            {
                _ = FlushTrailingTimePosAsync(wait);
                return;
            }
        }

        OnUi(() => ApplyMpvProperty(name, value));
    }

    private async Task FlushTrailingTimePosAsync(TimeSpan wait)
    {
        try { await Task.Delay(wait, _lifetimeCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        JsonElement? latest;
        lock (_timePosGate)
        {
            _trailingTimePosScheduled = false;
            latest = _trailingTimePos;
            _trailingTimePos = null;
            if (latest is not null) _lastTimePosAt = DateTime.UtcNow;
        }
        if (latest is not null)
            OnUi(() => ApplyMpvProperty("time-pos", latest));
    }

    private void ApplyMpvProperty(string name, JsonElement? value)
    {
        switch (name)
        {
            case "time-pos":
                if (!Seeking && TryGetDouble(value, out var t))
                    TimePos = t;
                break;
            case "duration":
                if (TryGetDouble(value, out var d)) Duration = d;
                break;
            case "pause":
                if (TryGetBool(value, out var p)) IsPaused = p;
                break;
            case "volume":
                if (TryGetDouble(value, out var v))
                {
                    // mpv → UI 동기화 시 setter 재진입 막기 위해 직접 백킹 변경
                    if (Math.Abs(_volume - v) > 0.5)
                    {
                        _volume = Math.Clamp(v, 0, 100);
                        Settings.Volume = (int)Math.Round(_volume);
                        Raise(nameof(Volume));
                    }
                }
                break;
            case "mute":
                if (TryGetBool(value, out var mt) && _muted != mt)
                {
                    _muted = mt; Settings.Muted = mt; Raise(nameof(IsMuted));
                }
                break;
            case "speed":
                if (TryGetDouble(value, out var sp) && Math.Abs(_speed - sp) > 0.001)
                {
                    _speed = sp; Settings.PlaybackRate = sp;
                    Raise(nameof(Speed)); Raise(nameof(SpeedDisplay));
                }
                break;
            case "filename":
                if (value is { ValueKind: JsonValueKind.String } se)
                    FileNameDisplay = se.GetString() ?? FileNameDisplay;
                break;
            case "path":
                if (value is { ValueKind: JsonValueKind.String } pathValue)
                    _activeMpvPath = pathValue.GetString();
                break;
            case "eof-reached":
                if (TryGetBool(value, out var eof)) IsAtEnd = eof;
                break;
            case "dwidth":
                if (TryGetDouble(value, out var dw)) SetVideoDisplayWidth(dw);
                break;
            case "dheight":
                if (TryGetDouble(value, out var dh)) SetVideoDisplayHeight(dh);
                break;
            // mouse-pos observe 폐기 — MainWindow의 GetCursorPos polling이 fullscreen
            // mouse 활동과 native video 입력을 담당. mpv 좌표계는 신뢰하지 않는다.
        }
    }

    private void OnFileLoaded()
    {
        Services.AppLog.Info($"OnFileLoaded: {CurrentMedia?.FileName}");
        OnUi(() =>
        {
            // 빠르게 Next를 누르면 이전 파일의 file-loaded가 새 파일 로딩 중에 도착한다.
            if (CurrentMedia is null || !PathsEqual(_activeMpvPath, CurrentMedia.FullPath))
            {
                Services.AppLog.Info(
                    $"  -> ignore stale file-loaded active={_activeMpvPath ?? "(none)"} current={CurrentMedia?.FullPath ?? "(none)"}");
                return;
            }

            State = IsPaused ? PlayerState.Paused : PlayerState.Playing;
            IsAtEnd = false;
            StatusMessage = "";
            // 재생 시작은 StartMedia가 loadfile과 함께 보낸다. 여기서 다시 풀면 로딩 중에 누른 일시정지가 사라진다.

            if (_pendingStartSec is { } startAt)
            {
                _pendingStartSec = null;
                if (IsTrimMode && HasTrimRange)
                    _ = _ipc.SetAbLoop(_trimInSec!.Value, _trimOutSec!.Value);
                if (startAt > 0)
                    _ = _ipc.SeekAbsolute(startAt);
            }
        });
    }

    private static readonly Random _rng = new();

    private void OnEndFile(string? reason)
    {
        Services.AppLog.Info($"OnEndFile reason={reason} repeat={Repeat} shuffle={Shuffle} hasNext={HasNext} idx={CurrentIndex} count={Playlist.Count}");
        OnUi(() =>
        {
            if (CurrentMedia is null || !PathsEqual(_activeMpvPath, CurrentMedia.FullPath))
            {
                Services.AppLog.Info(
                    $"  -> ignore stale end-file active={_activeMpvPath ?? "(none)"} current={CurrentMedia?.FullPath ?? "(none)"}");
                return;
            }

            var progress = reason is "eof" or "redirect" or "unknown" or null;
            if (progress)
            {
                if (IsTrimMode && HasTrimRange && CurrentMedia is not null)
                {
                    Services.AppLog.Info("  -> Trim preview replay");
                    IsAtEnd = true;
                    SeekTrimPreviewToIn();
                    return;
                }

                if (Repeat == RepeatMode.RepeatOne && CurrentMedia is not null)
                {
                    Services.AppLog.Info("  -> RepeatOne replay");
                    StartMedia(CurrentMedia, startAtSec: null);
                    return;
                }

                // Short clips may end before a large/slow directory has completed.
                // Resume this one EOF against the completed list, not a one-item shuffle/wrap.
                if (_pendingPlaylistRevision == _openRequestRevision &&
                    ReferenceEquals(CurrentMedia, _pendingPlaylistMedia))
                {
                    _pendingPlaylistEndReason = reason ?? "eof";
                    // 자동 진행을 기다리는 동안에도 mpv는 이미 파일을 내렸다 — 그 사이 재생/seek는 다시 로드해야 한다.
                    IsAtEnd = true;
                    return;
                }

                if (Shuffle)
                {
                    var rnd = PickRandomOfSameKind();
                    if (rnd is not null)
                    {
                        Services.AppLog.Info($"  -> Shuffle next (sameKind) -> {rnd.FileName}");
                        StartMedia(rnd, startAtSec: null);
                        return;
                    }
                }

                // AutoPlayNext는 일반 연속 재생을 제어한다. Repeat/Shuffle은 사용자가
                // 명시적으로 켠 진행 모드이므로 이 legacy setting보다 우선한다.
                if (!PlaybackEndPolicy.AllowsLinearAdvance(Settings.AutoPlayNext, Repeat))
                {
                    Services.AppLog.Info("  -> stop (AutoPlayNext disabled)");
                    EnterEndedState();
                    return;
                }

                // 자동 next는 같은 종류(영상↔영상, 음악↔음악)만 따라간다.
                // ComfyUI 같은 폴더의 음악 옆에 .png 미리보기가 섞여있어도 음악 → 다음 음악으로 진행.
                var nextSame = NextOfSameKind();
                if (nextSame is not null)
                {
                    Services.AppLog.Info($"  -> Next (sameKind) -> {nextSame.FileName}");
                    StartMedia(nextSame, startAtSec: null);
                    return;
                }

                if (Repeat == RepeatMode.RepeatAll)
                {
                    var firstSame = FirstOfSameKind();
                    if (firstSame is not null)
                    {
                        Services.AppLog.Info($"  -> RepeatAll wrap (sameKind) -> {firstSame.FileName}");
                        StartMedia(firstSame, startAtSec: null);
                        return;
                    }
                }

                Services.AppLog.Info("  -> stop (no more of same kind)");
                EnterEndedState();
            }
            else if (reason == "error")
            {
                if (CurrentMedia is not null)
                {
                    CurrentMedia.HasError = true;
                    CurrentMedia.ErrorMessage = L("PlaybackFailedShort");
                }
                SetLocalizedFailure(PlayerFailureKind.Media, "CannotPlayThisFile");
            }
        });
    }

    /// <summary>다음에 재생할 것이 없을 때 — mpv는 파일을 내리고 idle이므로 재생 버튼을 재생 모양으로, 다시 재생은 loadfile로 한다.</summary>
    private void EnterEndedState()
    {
        IsAtEnd = true;
        IsPaused = true;
    }

    /// <summary>현재 항목 다음 인덱스부터 같은 kind인 첫 항목.</summary>
    private MediaItem? NextOfSameKind()
    {
        if (CurrentMedia is null) return null;
        var kind = CurrentMedia.Kind;
        var idx = CurrentIndex;
        for (var i = idx + 1; i < Playlist.Count; i++)
            if (Playlist[i].Kind == kind) return Playlist[i];
        return null;
    }

    /// <summary>현재 항목 이전 인덱스부터 거꾸로 가서 같은 kind인 첫 항목.</summary>
    private MediaItem? PrevOfSameKind()
    {
        if (CurrentMedia is null) return null;
        var kind = CurrentMedia.Kind;
        var idx = CurrentIndex;
        if (idx < 0) return null;
        for (var i = idx - 1; i >= 0; i--)
            if (Playlist[i].Kind == kind) return Playlist[i];
        return null;
    }

    /// <summary>재생목록 처음부터 같은 kind인 첫 항목 (RepeatAll wrap용).</summary>
    private MediaItem? FirstOfSameKind()
    {
        if (CurrentMedia is null) return null;
        var kind = CurrentMedia.Kind;
        return Playlist.FirstOrDefault(m => m.Kind == kind);
    }

    /// <summary>재생목록 마지막부터 거꾸로 가서 같은 kind인 첫 항목 (RepeatAll wrap-prev용).</summary>
    private MediaItem? LastOfSameKind()
    {
        if (CurrentMedia is null) return null;
        var kind = CurrentMedia.Kind;
        for (var i = Playlist.Count - 1; i >= 0; i--)
            if (Playlist[i].Kind == kind) return Playlist[i];
        return null;
    }

    /// <summary>같은 kind 중 현재 곡 외에서 랜덤 하나 (Shuffle 자동 next).</summary>
    private void TouchRecent(string path)
    {
        // 같은 path 있으면 제거 후 맨 위에 다시 → 최신이 0번
        RemoveRecent(path, save: false);
        Recents.Insert(0, new RecentItem(path));
        while (Recents.Count > MaxRecents) Recents.RemoveAt(Recents.Count - 1);
        Settings.RecentFiles = Recents.Select(r => r.FullPath).ToList();
        Interlocked.Increment(ref _recentsRevision);
    }

    public int PruneMissingRecents(bool save = true)
    {
        var removed = 0;
        for (var i = Recents.Count - 1; i >= 0; i--)
        {
            var path = Recents[i].FullPath;
            if (!RecentPathService.IsConfirmedMissing(path)) continue;
            Recents.RemoveAt(i);
            removed++;
        }

        if (removed > 0)
        {
            Interlocked.Increment(ref _recentsRevision);
            Settings.RecentFiles = Recents.Select(r => r.FullPath).ToList();
            if (save) SaveSettingsNow();
        }

        return removed;
    }

    private long _recentsRevision;
    private int _recentPruneInFlight;

    /// <summary>
    /// 최근 파일의 존재 확인은 느린 volume에서도 UI를 멈추지 않게 worker에서 수행한다.
    /// ObservableCollection과 설정 반영만 호출 UI context로 돌아온 뒤 처리한다.
    /// </summary>
    public async Task<int> PruneMissingRecentsAsync(bool save = true)
    {
        if (Interlocked.Exchange(ref _recentPruneInFlight, 1) != 0) return 0;

        try
        {
            var revision = Volatile.Read(ref _recentsRevision);
            var snapshot = Recents.Select(r => r.FullPath).ToArray();
            if (snapshot.Length == 0) return 0;

            var missing = await Task.Run(() =>
            {
                var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in snapshot)
                {
                    if (RecentPathService.IsConfirmedMissing(path))
                        result.Add(path);
                }

                // 로컬 파일이 probe 직후 복구되는 작은 경쟁 구간도 worker 안에서
                // 한 번 더 확인한다. 외장/네트워크의 불확실한 경로는 서비스가 보존한다.
                foreach (var path in result.ToArray())
                {
                    if (!RecentPathService.IsConfirmedMissing(path))
                        result.Remove(path);
                }
                return result;
            }, _lifetimeCts.Token);

            if (missing.Count == 0 || _lifetimeCts.IsCancellationRequested) return 0;
            if (revision != Volatile.Read(ref _recentsRevision)) return 0;

            var removed = 0;
            for (var i = Recents.Count - 1; i >= 0; i--)
            {
                var path = Recents[i].FullPath;
                if (!missing.Contains(path)) continue;
                Recents.RemoveAt(i);
                removed++;
            }

            if (removed > 0)
            {
                Interlocked.Increment(ref _recentsRevision);
                Settings.RecentFiles = Recents.Select(r => r.FullPath).ToList();
                if (save)
                {
                    var lifetimeToken = _lifetimeCts.Token;
                    _ = _ui.BeginInvoke(new Action(() =>
                    {
                        if (!lifetimeToken.IsCancellationRequested)
                            SaveSettingsNow();
                    }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }
            }

            return removed;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            Volatile.Write(ref _recentPruneInFlight, 0);
        }
    }

    public bool RemoveRecent(string path, bool save = true)
    {
        var removed = false;
        for (var i = Recents.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(Recents[i].FullPath, path, StringComparison.OrdinalIgnoreCase)) continue;
            Recents.RemoveAt(i);
            removed = true;
        }

        if (removed)
        {
            Interlocked.Increment(ref _recentsRevision);
            Settings.RecentFiles = Recents.Select(r => r.FullPath).ToList();
            if (save) SaveSettingsNow();
        }

        return removed;
    }

    public void ClearRecents()
    {
        if (Recents.Count == 0 && Settings.RecentFiles is not { Count: > 0 }) return;
        Recents.Clear();
        Settings.RecentFiles = new List<string>();
        Interlocked.Increment(ref _recentsRevision);
        SaveSettingsNow();
    }

    private MediaItem? PickRandomOfSameKind()
    {
        if (CurrentMedia is null) return null;
        var kind = CurrentMedia.Kind;
        var pool = Playlist.Where(m => m.Kind == kind && m != CurrentMedia).ToList();
        if (pool.Count == 0) return null;
        return pool[_rng.Next(pool.Count)];
    }

    // ============================================================
    // drag / drop
    // ============================================================

    public bool TryOpenDroppedFiles(string[] files)
    {
        if (files is null || files.Length == 0) return false;
        // 1. 미디어 + 자막 분리. 미디어가 있으면 그걸 열고, 자막만 있으면 현재 영상에 add-sub.
        var media = files.FirstOrDefault(f => File.Exists(f) && MediaKindExtensions.IsSupported(f));
        var subs  = files.Where(f => File.Exists(f) && MediaKindExtensions.IsSubtitle(f)).ToList();

        if (media is not null)
        {
            // 목록 스캔이 background에서 끝난 뒤 파일 로드와 자막 추가를 순서대로 보낸다.
            StartOpenPath(media, subs);
            return true;
        }

        // 폴더 드롭도 UI thread에서 파일 metadata를 읽지 않는다. 여러 폴더면 첫 playable 폴더 사용.
        var directories = files.Where(Directory.Exists).ToArray();
        if (directories.Length > 0)
        {
            OpenFirstPlayableFolder(directories, subs);
            return true;
        }

        // 자막만 드롭됐고 현재 영상이 있으면 add-sub
        if (subs.Count > 0 && _ipc.IsConnected)
        {
            if (CurrentMedia is null)
            {
                Toast?.Invoke(L("NoVideoForSubtitle"));
                return true;
            }
            if (CurrentMedia.Kind != MediaKind.Video)
            {
                Toast?.Invoke(L("SubtitleOnlyVideo"));
                return true;
            }
            foreach (var s in subs)
            {
                _ = _ipc.LoadSubtitle(s);
            }
            Toast?.Invoke(LF("SubtitlesAdded", subs.Count));
            return true;
        }

        return false;
    }

    // ============================================================
    // helpers
    // ============================================================

    private static bool TryGetDouble(JsonElement? value, out double result)
    {
        result = 0;
        if (value is null) return false;
        var v = value.Value;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDouble(out result),
            JsonValueKind.Null => false,
            _ => false
        };
    }
    private static bool TryGetBool(JsonElement? value, out bool result)
    {
        result = false;
        if (value is null) return false;
        var v = value.Value;
        if (v.ValueKind is JsonValueKind.True) { result = true; return true; }
        if (v.ValueKind is JsonValueKind.False) { result = false; return true; }
        return false;
    }

    private static bool PathsEqual(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SetVideoDisplayWidth(double value)
    {
        var next = value > 0 ? value : 0;
        if (Math.Abs(_videoDisplayWidth - next) < 0.5)
            return;
        _videoDisplayWidth = next;
        Raise(nameof(VideoDisplayAspectRatio));
    }

    private void SetVideoDisplayHeight(double value)
    {
        var next = value > 0 ? value : 0;
        if (Math.Abs(_videoDisplayHeight - next) < 0.5)
            return;
        _videoDisplayHeight = next;
        Raise(nameof(VideoDisplayAspectRatio));
    }

    private void ResetVideoDisplaySize()
    {
        if (_videoDisplayWidth == 0 && _videoDisplayHeight == 0)
            return;
        _videoDisplayWidth = 0;
        _videoDisplayHeight = 0;
        Raise(nameof(VideoDisplayAspectRatio));
    }

    private static string L(string key) => LocalizationService.T(key);
    private static string LF(string key, params object?[] args) => LocalizationService.F(key, args);

    private void OnLanguageChanged()
    {
        OnUi(() =>
        {
            Raise(nameof(UpdateTooltip));
            Raise(nameof(RepeatTooltip));
            Raise(nameof(ShuffleTooltip));
            Raise(nameof(PlaylistSortDisplay));
            Raise(nameof(AudioStatus));
            Raise(nameof(LoadingTitle));
            Raise(nameof(LoadingHint));
            Raise(nameof(FailureTitle));
            if (_statusMessageKey is { } statusKey)
            {
                Set(
                    ref _statusMessage,
                    LF(statusKey, _statusMessageArgs),
                    nameof(StatusMessage));
            }
        });
    }

    private void OnUi(Action a)
    {
        if (_ui.CheckAccess()) a();
        else _ui.BeginInvoke(a);
    }

    public bool PersistSettings(double windowW, double windowH, double? left, double? top, bool maximized)
    {
        Settings.WindowWidth = windowW;
        Settings.WindowHeight = windowH;
        Settings.WindowLeft = left;
        Settings.WindowTop = top;
        Settings.WindowMaximized = maximized;
        return _settingsSvc.TrySave(Settings, out _);
    }

    /// <summary>
    /// 사용자 명시 액션(Recent 항목 제거/모두 비우기) 직후 디스크 즉시 반영.
    /// Volume/Speed 같은 자주 변하는 값은 close 시 batch save로 두고, 사용자 인지 액션만 즉시.
    /// </summary>
    public bool SaveSettingsNow()
    {
        if (_settingsSvc.TrySave(Settings, out _))
            return true;

        Toast?.Invoke(L("SettingsSaveFailedToast"));
        return false;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Raise(n);
        return true;
    }

    public void Dispose()
    {
        CancelPendingPlaylist();
        try { _lifetimeCts.Cancel(); } catch { }
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        _ipc.Dispose();
        _lifetimeCts.Dispose();
    }
}
