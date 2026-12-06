using System.Collections.ObjectModel;
using System.IO;
using Launcher.App.Services;
using Launcher.Core.Models;
using Launcher.Core.Policies;
using Launcher.Core.Services;
using Launcher.Core.Validation;

namespace Launcher.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private const string SettingsSaveError = "Не удалось сохранить настройки. Проверьте доступ к папке GameData и свободное место, затем повторите попытку.";
    private readonly ILauncherServerClient _serverClient;
    private readonly ISettingsStore _settingsStore;
    private readonly ISystemMemoryProvider _memoryProvider;
    private readonly LauncherOperationCoordinator _operationCoordinator;
    private readonly LauncherUpdateCoordinator _updateCoordinator;
    private readonly IProfileFileManager _profileFileManager;
    private readonly IManagedPackRemovalConfirmation _packRemovalConfirmation;
    private readonly IAppLogger _logger;
    private Task<bool> _pendingSettingsSave = Task.FromResult(true);
    private bool _settingsLoaded;
    private long _settingsConnectionRevision;
    private LauncherSettings _settings = new();
    private BootstrapConfiguration? _bootstrap;
    private LauncherScreen _screen = LauncherScreen.Onboarding;
    private LauncherScreen _settingsReturnScreen = LauncherScreen.Onboarding;
    private string _serverUrlBeforeSettings = string.Empty;
    private string _serverUrl = string.Empty;
    private string _serverName = string.Empty;
    private string _nickname = string.Empty;
    private GameProfile? _selectedProfile;
    private int _ramMb = RamPolicy.MinimumRamMb;
    private int _maximumRamMb = RamPolicy.MinimumRamMb;
    private long _totalMemoryMb = 8 * 1024;
    private string _statusText = "Ожидание";
    private string? _errorText;
    private bool _isBusy;
    private bool _isChangingServer;
    private bool _hasConnectionFailure;
    private bool _isGamePreparing;
    private bool _isGameRunning;
    private bool _isProgressIndeterminate = true;
    private double _progressValue;
    private string _progressDetails = string.Empty;
    private string _playButtonText = "ИГРАТЬ";
    private CancellationTokenSource? _gameLaunchCancellation;
    private GameLaunchMode? _activeLaunchMode;
    private LauncherUpdateInfo? _availableUpdate;
    private string _updateStatusText = string.Empty;
    private double _updateProgressValue;
    private bool _isUpdateProgressVisible;
    private bool _isUpdateDownloaded;
    private bool _isUpdateOfferDismissed;

    public MainViewModel(
        ILauncherServerClient serverClient,
        ISettingsStore settingsStore,
        ISystemMemoryProvider memoryProvider,
        LauncherOperationCoordinator operationCoordinator,
        LauncherUpdateCoordinator updateCoordinator,
        IProfileFileManager profileFileManager,
        IManagedPackRemovalConfirmation packRemovalConfirmation,
        IAppLogger logger)
    {
        _serverClient = serverClient;
        _settingsStore = settingsStore;
        _memoryProvider = memoryProvider;
        _operationCoordinator = operationCoordinator;
        _updateCoordinator = updateCoordinator;
        _profileFileManager = profileFileManager;
        _packRemovalConfirmation = packRemovalConfirmation;
        _logger = logger;

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, CanConnect);
        PlayCommand = new AsyncRelayCommand(() => PlayAsync(GameLaunchMode.Server), () => !IsBusy);
        SingleplayerCommand = new AsyncRelayCommand(() => PlayAsync(GameLaunchMode.Singleplayer), () => !IsBusy);
        RepairCommand = new AsyncRelayCommand(
            RepairAsync,
            () => !IsBusy && _bootstrap is not null && SelectedProfile is not null);
        OpenGameFolderCommand = new RelayCommand(
            () => OpenProfileDirectory(ProfileDirectoryKind.Game),
            CanOpenProfileDirectory);
        OpenModsFolderCommand = new RelayCommand(
            () => OpenProfileDirectory(ProfileDirectoryKind.Mods),
            CanOpenProfileDirectory);
        OpenResourcePacksFolderCommand = new RelayCommand(
            () => OpenProfileDirectory(ProfileDirectoryKind.ResourcePacks),
            CanOpenProfileDirectory);
        OpenShaderPacksFolderCommand = new RelayCommand(
            () => OpenProfileDirectory(ProfileDirectoryKind.ShaderPacks),
            CanOpenProfileDirectory);
        DeleteManagedPackCommand = new AsyncRelayCommand(DeleteManagedPackAsync, CanDeleteManagedPack);
        CancelGameCommand = new RelayCommand(CancelGame, () => IsGamePreparing);
        OpenSettingsCommand = new RelayCommand(OpenSettings, () => !IsBusy);
        CancelSettingsCommand = new AsyncRelayCommand(FinishSettingsAsync, () => !IsBusy);
        ChangeServerCommand = new RelayCommand(BeginServerChange, () => !IsBusy);
        CheckForUpdatesCommand = new AsyncRelayCommand(
            CheckForUpdatesManuallyAsync,
            () => !IsBusy && _updateCoordinator.IsInstalled);
        DownloadUpdateCommand = new AsyncRelayCommand(
            DownloadUpdateAsync,
            () => !IsBusy && _availableUpdate is not null && !IsUpdateDownloaded);
        ApplyUpdateCommand = new RelayCommand(
            ApplyUpdateAndRestart,
            () => !IsBusy && _availableUpdate is not null && IsUpdateDownloaded);
        DismissUpdateOfferCommand = new RelayCommand(DismissUpdateOffer, () => !IsBusy);

        UpdateStatusText = _updateCoordinator.IsPortable
            ? "Portable-режим: проверка обновлений выполняется вручную."
            : _updateCoordinator.IsInstalled
                ? "Проверка обновлений выполняется вручную."
                : "Development mode: Velopack update недоступен. Проверка обновлений работает только в установленной версии Launcher.";
    }

    public string Version => $"v{_updateCoordinator.CurrentVersion}";

    public ObservableCollection<GameProfile> Profiles { get; } = [];

    public AsyncRelayCommand ConnectCommand { get; }

    public AsyncRelayCommand PlayCommand { get; }

    public AsyncRelayCommand SingleplayerCommand { get; }

    public AsyncRelayCommand RepairCommand { get; }

    public RelayCommand OpenGameFolderCommand { get; }

    public RelayCommand OpenModsFolderCommand { get; }

    public RelayCommand OpenResourcePacksFolderCommand { get; }

    public RelayCommand OpenShaderPacksFolderCommand { get; }

    public AsyncRelayCommand DeleteManagedPackCommand { get; }

    public RelayCommand CancelGameCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public AsyncRelayCommand CancelSettingsCommand { get; }

    public RelayCommand ChangeServerCommand { get; }

    public AsyncRelayCommand CheckForUpdatesCommand { get; }

    public AsyncRelayCommand DownloadUpdateCommand { get; }

    public RelayCommand ApplyUpdateCommand { get; }

    public RelayCommand DismissUpdateOfferCommand { get; }

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    public double UpdateProgressValue
    {
        get => _updateProgressValue;
        private set => SetProperty(ref _updateProgressValue, value);
    }

    public bool IsUpdateProgressVisible
    {
        get => _isUpdateProgressVisible;
        private set => SetProperty(ref _isUpdateProgressVisible, value);
    }

    public bool HasAvailableUpdate => _availableUpdate is not null;

    public bool IsUpdateOfferVisible => HasAvailableUpdate && !_isUpdateOfferDismissed;

    public bool IsUpdateOfferDownloadVisible => IsUpdateOfferVisible && !IsUpdateDownloaded;

    public bool IsUpdateOfferApplyVisible => IsUpdateOfferVisible && IsUpdateDownloaded;

    public string UpdateOfferText => _availableUpdate is null
        ? string.Empty
        : $"Доступна новая версия {_availableUpdate.Version}";

    public bool IsUpdateDownloaded
    {
        get => _isUpdateDownloaded;
        private set
        {
            if (SetProperty(ref _isUpdateDownloaded, value))
            {
                DownloadUpdateCommand.RaiseCanExecuteChanged();
                ApplyUpdateCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(IsUpdateOfferDownloadVisible));
                OnPropertyChanged(nameof(IsUpdateOfferApplyVisible));
            }
        }
    }

    public LauncherScreen Screen
    {
        get => _screen;
        private set => SetProperty(ref _screen, value);
    }

    public string ServerUrl
    {
        get => _serverUrl;
        set
        {
            if (SetProperty(ref _serverUrl, value))
            {
                OnPropertyChanged(nameof(ServerUrlValidationText));
                OnPropertyChanged(nameof(HasServerUrlValidationError));
                ConnectCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string? ServerUrlValidationText =>
        string.IsNullOrWhiteSpace(ServerUrl) ||
        ServerUrlNormalizer.TryNormalize(ServerUrl, out _, out string? validationError)
            ? null
            : validationError;

    public bool HasServerUrlValidationError => ServerUrlValidationText is not null;

    public string ServerName
    {
        get => _serverName;
        private set => SetProperty(ref _serverName, value);
    }

    public string Nickname
    {
        get => _nickname;
        set
        {
            if (SetProperty(ref _nickname, value))
            {
                ScheduleSettingsSave();
            }
        }
    }

    public GameProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                RepairCommand.RaiseCanExecuteChanged();
                RaiseProfileFileCommandCanExecuteChanged();
                ScheduleSettingsSave(value);
            }
        }
    }

    public int RamMb
    {
        get => _ramMb;
        set
        {
            int normalized = RamPolicy.Normalize(value, _totalMemoryMb);
            if (SetProperty(ref _ramMb, normalized))
            {
                OnPropertyChanged(nameof(RamDisplay));
                ScheduleSettingsSave();
            }
        }
    }

    public int MaximumRamMb
    {
        get => _maximumRamMb;
        private set => SetProperty(ref _maximumRamMb, value);
    }

    public string RamDisplay => $"{RamMb / 1024.0:0.#} GB";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                ConnectCommand.RaiseCanExecuteChanged();
                PlayCommand.RaiseCanExecuteChanged();
                SingleplayerCommand.RaiseCanExecuteChanged();
                RepairCommand.RaiseCanExecuteChanged();
                OpenSettingsCommand.RaiseCanExecuteChanged();
                CancelSettingsCommand.RaiseCanExecuteChanged();
                ChangeServerCommand.RaiseCanExecuteChanged();
                CheckForUpdatesCommand.RaiseCanExecuteChanged();
                DownloadUpdateCommand.RaiseCanExecuteChanged();
                ApplyUpdateCommand.RaiseCanExecuteChanged();
                DismissUpdateOfferCommand.RaiseCanExecuteChanged();
                RaiseProfileFileCommandCanExecuteChanged();
            }
        }
    }

    public bool IsChangingServer
    {
        get => _isChangingServer;
        private set
        {
            if (SetProperty(ref _isChangingServer, value))
            {
                OnPropertyChanged(nameof(OnboardingTitle));
                OnPropertyChanged(nameof(OnboardingDescription));
            }
        }
    }

    public bool HasConnectionFailure
    {
        get => _hasConnectionFailure;
        private set
        {
            if (SetProperty(ref _hasConnectionFailure, value))
            {
                OnPropertyChanged(nameof(ConnectButtonText));
            }
        }
    }

    public string ConnectButtonText => HasConnectionFailure ? "ПОВТОРИТЬ" : "ПОДКЛЮЧИТЬСЯ";

    public bool IsGamePreparing
    {
        get => _isGamePreparing;
        private set
        {
            if (SetProperty(ref _isGamePreparing, value))
            {
                CancelGameCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsGameRunning
    {
        get => _isGameRunning;
        private set
        {
            if (SetProperty(ref _isGameRunning, value))
            {
                DeleteManagedPackCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    public string ProgressDetails
    {
        get => _progressDetails;
        private set
        {
            if (SetProperty(ref _progressDetails, value))
            {
                OnPropertyChanged(nameof(HasProgressDetails));
            }
        }
    }

    public bool HasProgressDetails => !string.IsNullOrWhiteSpace(ProgressDetails);

    public string PlayButtonText
    {
        get => _playButtonText;
        private set => SetProperty(ref _playButtonText, value);
    }

    public string OnboardingTitle => IsChangingServer ? "Настройки сервера" : "Добро пожаловать";

    public string OnboardingDescription => IsChangingServer
        ? "Укажите новый URL. Текущий сервер сохранится, если подключение не удастся."
        : "Введите адрес игрового сервера";

    public async Task InitializeAsync()
    {
        try
        {
            _totalMemoryMb = _memoryProvider.GetTotalPhysicalMemoryMb();
        }
        catch (Exception exception)
        {
            _logger.Error("Physical memory detection failed; fallback value will be used.", exception);
            _totalMemoryMb = 8 * 1024;
        }

        MaximumRamMb = RamPolicy.GetMaximumRamMb(_totalMemoryMb);
        _settings = await _settingsStore.LoadAsync();
        _nickname = _settings.Nickname ?? string.Empty;
        OnPropertyChanged(nameof(Nickname));
        _ramMb = _settings.RamMb > 0
            ? RamPolicy.Normalize(_settings.RamMb, _totalMemoryMb)
            : RamPolicy.GetDefaultRamMb(_totalMemoryMb);
        OnPropertyChanged(nameof(RamMb));
        OnPropertyChanged(nameof(RamDisplay));
        _settingsLoaded = true;

        if (string.IsNullOrWhiteSpace(_settings.ServerUrl))
        {
            Screen = LauncherScreen.Onboarding;
            StatusText = "Ожидание";
            return;
        }

        ServerUrl = _settings.ServerUrl;
        Screen = LauncherScreen.Onboarding;
        StatusText = "Ожидание";
    }

    public Task AutoConnectAsync() => string.IsNullOrWhiteSpace(_settings.ServerUrl)
        ? Task.CompletedTask
        : ConnectAsync();

    public async Task CheckForUpdatesOnStartupAsync()
    {
        if (!_updateCoordinator.IsInstalled)
        {
            _logger.Info("Automatic update check skipped: Launcher is not installed.");
            return;
        }

        _logger.Info("Automatic update check started.");
        try
        {
            LauncherUpdateInfo? update = await _updateCoordinator.CheckForUpdatesAsync(
                CancellationToken.None);
            if (update is null)
            {
                _logger.Info("Automatic update check completed: no update.");
                return;
            }

            SetAvailableUpdate(update);
            UpdateStatusText = $"Доступна версия {update.Version}.";
            _logger.Info(
                $"Automatic update available: current={_updateCoordinator.CurrentVersion}, " +
                $"available={update.Version}.");
        }
        catch (LauncherUpdateException exception)
        {
            _logger.Info($"Automatic update check failed: {exception.UserMessage}");
        }
        catch (Exception exception)
        {
            _logger.Error("Automatic update check failed unexpectedly.", exception);
        }
    }

    private async Task ConnectAsync()
    {
        ErrorText = null;
        if (!ServerUrlNormalizer.TryNormalize(ServerUrl, out Uri? bootstrapUri, out string? validationError))
        {
            ErrorText = validationError;
            StatusText = "Ошибка";
            return;
        }

        LauncherScreen connectionScreen = Screen;
        HasConnectionFailure = false;
        IsBusy = true;
        _logger.Info($"Connecting to launcher server: {bootstrapUri}");

        try
        {
            StatusText = "Подключение...";
            BootstrapConfiguration bootstrap = await _serverClient.GetBootstrapAsync(
                bootstrapUri!,
                CancellationToken.None);

            StatusText = "Подключение...";
            IReadOnlyList<GameProfile> profiles = await _serverClient.GetProfilesAsync(
                bootstrap,
                CancellationToken.None);

            GameProfile selected = SelectProfile(profiles, bootstrap.DefaultProfileId, _settings.SelectedProfileId);
            LauncherSettings newSettings = new()
            {
                ServerUrl = bootstrap.BootstrapUri.AbsoluteUri,
                Nickname = Nickname,
                SelectedProfileId = selected.Id,
                RamMb = RamMb,
            };
            if (!await QueueSettingsSaveAsync(() => newSettings, confirmsServer: true))
            {
                StatusText = "Ошибка";
                return;
            }

            _bootstrap = bootstrap;
            Profiles.Clear();
            foreach (GameProfile profile in profiles)
            {
                Profiles.Add(profile);
            }

            _selectedProfile = selected;
            OnPropertyChanged(nameof(SelectedProfile));
            ServerName = bootstrap.ServerName;
            ServerUrl = bootstrap.BootstrapUri.AbsoluteUri;
            IsChangingServer = false;
            Screen = LauncherScreen.Main;
            StatusText = "Готово";
            _logger.Info($"Connected to '{bootstrap.ServerName}' with {profiles.Count} profile(s).");
        }
        catch (ServerConnectionException exception)
        {
            _logger.Error(exception.Message, exception);
            ErrorText = exception.UserMessage;
            StatusText = "Ошибка";
            HasConnectionFailure = connectionScreen == LauncherScreen.Onboarding;
            Screen = connectionScreen == LauncherScreen.Settings
                ? LauncherScreen.Settings
                : LauncherScreen.Onboarding;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Error("Could not persist launcher settings.", exception);
            ErrorText = "Подключение выполнено, но настройки не удалось сохранить.";
            StatusText = "Ошибка";
            HasConnectionFailure = connectionScreen == LauncherScreen.Onboarding;
            Screen = connectionScreen == LauncherScreen.Settings
                ? LauncherScreen.Settings
                : LauncherScreen.Onboarding;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenSettings()
    {
        _settingsReturnScreen = Screen;
        _serverUrlBeforeSettings = ServerUrl;
        IsChangingServer = true;
        ErrorText = null;
        ServerUrl = _bootstrap?.BootstrapUri.AbsoluteUri
            ?? (string.IsNullOrWhiteSpace(ServerUrl) ? _settings.ServerUrl ?? string.Empty : ServerUrl);
        Screen = LauncherScreen.Settings;
    }

    public async Task FinishSettingsAsync()
    {
        if (!await FlushSettingsAsync())
        {
            return;
        }

        IsChangingServer = false;
        ErrorText = null;

        if (_bootstrap is null)
        {
            ServerUrl = _serverUrlBeforeSettings;
            Screen = _settingsReturnScreen;
            return;
        }

        ServerUrl = _bootstrap.BootstrapUri.AbsoluteUri;
        Screen = LauncherScreen.Main;
        StatusText = "Готово";
    }

    private void BeginServerChange()
    {
        HasConnectionFailure = false;
        ErrorText = null;
        ServerUrl = string.Empty;
        StatusText = "Ожидание";
    }

    public async Task CheckForUpdatesManuallyAsync()
    {
        IsBusy = true;
        UpdateStatusText = "Проверка обновлений...";
        IsUpdateProgressVisible = false;
        IsUpdateDownloaded = false;
        SetAvailableUpdate(null);

        try
        {
            LauncherUpdateInfo? update = await _updateCoordinator.CheckForUpdatesAsync(CancellationToken.None);
            SetAvailableUpdate(update);
            UpdateStatusText = update is null
                ? "Установлена актуальная версия."
                : $"Доступна версия {update.Version}.";
        }
        catch (LauncherUpdateException exception)
        {
            _logger.Error(exception.Message, exception);
            UpdateStatusText = exception.UserMessage;
        }
        catch (Exception exception)
        {
            _logger.Error("Unexpected Launcher update check failure.", exception);
            UpdateStatusText = "Ошибка проверки обновления. Launcher продолжит работать.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DownloadUpdateAsync()
    {
        if (_availableUpdate is null)
        {
            UpdateStatusText = "Сначала проверьте наличие обновления.";
            return;
        }

        IsBusy = true;
        IsUpdateProgressVisible = true;
        UpdateProgressValue = 0;
        UpdateStatusText = "Загрузка обновления...";
        Progress<int> progress = new(value => UpdateProgressValue = value);

        try
        {
            await _updateCoordinator.DownloadUpdateAsync(
                _availableUpdate,
                progress,
                CancellationToken.None);
            UpdateProgressValue = 100;
            IsUpdateDownloaded = true;
            UpdateStatusText = "Обновление загружено. Перезапустите Launcher для установки.";
        }
        catch (LauncherUpdateException exception)
        {
            _logger.Error(exception.Message, exception);
            IsUpdateProgressVisible = false;
            UpdateStatusText = exception.UserMessage;
        }
        catch (Exception exception)
        {
            _logger.Error("Unexpected Launcher update download failure.", exception);
            IsUpdateProgressVisible = false;
            UpdateStatusText = "Не удалось скачать обновление.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyUpdateAndRestart()
    {
        if (_availableUpdate is null || !IsUpdateDownloaded)
        {
            UpdateStatusText = "Сначала скачайте обновление.";
            return;
        }

        try
        {
            UpdateStatusText = "Перезапуск для установки обновления...";
            _updateCoordinator.ApplyUpdateAndRestart(_availableUpdate);
        }
        catch (LauncherUpdateException exception)
        {
            _logger.Error(exception.Message, exception);
            UpdateStatusText = exception.UserMessage;
        }
        catch (Exception exception)
        {
            _logger.Error("Unexpected Launcher update apply failure.", exception);
            UpdateStatusText = "Не удалось применить обновление и перезапустить Launcher.";
        }
    }

    private void SetAvailableUpdate(LauncherUpdateInfo? update)
    {
        _availableUpdate = update;
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(IsUpdateOfferVisible));
        OnPropertyChanged(nameof(IsUpdateOfferDownloadVisible));
        OnPropertyChanged(nameof(IsUpdateOfferApplyVisible));
        OnPropertyChanged(nameof(UpdateOfferText));
        DownloadUpdateCommand.RaiseCanExecuteChanged();
        ApplyUpdateCommand.RaiseCanExecuteChanged();
    }

    private void DismissUpdateOffer()
    {
        _isUpdateOfferDismissed = true;
        OnPropertyChanged(nameof(IsUpdateOfferVisible));
        OnPropertyChanged(nameof(IsUpdateOfferDownloadVisible));
        OnPropertyChanged(nameof(IsUpdateOfferApplyVisible));
    }

    private bool CanOpenProfileDirectory() => SelectedProfile is not null;

    private bool CanDeleteManagedPack() =>
        SelectedProfile is not null &&
        !IsBusy &&
        !IsGameRunning &&
        !_operationCoordinator.IsActive;

    private void RaiseProfileFileCommandCanExecuteChanged()
    {
        OpenGameFolderCommand.RaiseCanExecuteChanged();
        OpenModsFolderCommand.RaiseCanExecuteChanged();
        OpenResourcePacksFolderCommand.RaiseCanExecuteChanged();
        OpenShaderPacksFolderCommand.RaiseCanExecuteChanged();
        DeleteManagedPackCommand.RaiseCanExecuteChanged();
    }

    private void OpenProfileDirectory(ProfileDirectoryKind directoryKind)
    {
        ErrorText = null;
        if (SelectedProfile is null)
        {
            ErrorText = "Выберите игровую сборку.";
            return;
        }

        try
        {
            _profileFileManager.OpenDirectory(SelectedProfile.Id, directoryKind);
        }
        catch (Exception exception)
        {
            _logger.Error(
                $"Could not open profile directory: profile={SelectedProfile.Id}, kind={directoryKind}.",
                exception);
            StatusText = "Ошибка";
            ErrorText = "Не удалось открыть папку выбранной сборки. Подробности записаны в лог.";
        }
    }

    private async Task DeleteManagedPackAsync()
    {
        ErrorText = null;
        if (SelectedProfile is null)
        {
            ErrorText = "Выберите игровую сборку.";
            return;
        }

        if (!CanDeleteManagedPack())
        {
            ErrorText = "Дождитесь завершения запуска, проверки или другой операции Launcher.";
            return;
        }

        GameProfile selectedProfile = SelectedProfile;
        if (!_packRemovalConfirmation.Confirm(selectedProfile))
        {
            return;
        }

        if (!CanDeleteManagedPack())
        {
            ErrorText = "Другая операция Launcher уже началась. Удаление отменено.";
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressDetails = string.Empty;
        StatusText = "Удаление файлов сборки...";
        try
        {
            ManagedPackRemovalResult result = await Task.Run(() =>
                _operationCoordinator.RemoveManagedFilesAsync(selectedProfile, CancellationToken.None));
            if (!result.RemovedState)
            {
                StatusText = "Установленная сборка не найдена";
                ProgressDetails = "Состояние управляемых файлов отсутствует; пользовательские данные не изменены.";
            }
            else
            {
                StatusText = "Требуется загрузка сборки";
                ProgressDetails =
                    $"Удалено управляемых файлов: {result.DeletedFiles}; отсутствовало: {result.MissingFiles}. " +
                    "Следующий запуск или проверка скачает сборку заново.";
            }
        }
        catch (PackSyncException exception)
        {
            _logger.Error(exception.Message, exception);
            StatusText = "Ошибка";
            ErrorText = exception.UserMessage;
        }
        catch (Exception exception)
        {
            _logger.Error("Unexpected managed pack removal failure.", exception);
            StatusText = "Ошибка";
            ErrorText = "Не удалось удалить файлы сборки. Подробности записаны в лог.";
        }
        finally
        {
            IsProgressIndeterminate = true;
            IsBusy = false;
        }
    }

    private async Task PlayAsync(GameLaunchMode mode)
    {
        ErrorText = null;
        if (_bootstrap is null)
        {
            ErrorText = "Сначала подключитесь к серверу.";
        }
        else if (SelectedProfile is null)
        {
            ErrorText = "Выберите игровую сборку.";
        }
        else if (NicknameValidator.GetError(Nickname) is string nicknameError)
        {
            ErrorText = nicknameError;
        }
        else if (!RamPolicy.IsValid(RamMb, _totalMemoryMb))
        {
            ErrorText = "Выберите допустимый объём RAM.";
        }
        else
        {
            GameProfile selectedProfile = SelectedProfile;
            GameLaunchRequest request;
            try
            {
                request = GameLaunchRequestFactory.Create(selectedProfile, Nickname, RamMb, mode);
            }
            catch (GameLaunchException exception)
            {
                ErrorText = exception.UserMessage;
                StatusText = "Ошибка";
                return;
            }

            ScheduleSettingsSave();
            _activeLaunchMode = mode;
            StatusText = WithLaunchMode("Подготовка Minecraft...");
            IsBusy = true;
            IsGamePreparing = true;
            IsGameRunning = false;
            IsProgressIndeterminate = true;
            ProgressValue = 0;
            ProgressDetails = string.Empty;
            PlayButtonText = "ПОДГОТОВКА...";
            _gameLaunchCancellation = new CancellationTokenSource();
            Progress<PackSyncProgress> packProgress = new(UpdatePackProgress);
            Progress<GameLaunchProgress> gameProgress = new(UpdateGameProgress);

            try
            {
                (PackSyncResult _, GameLaunchResult result) = await Task.Run(() =>
                    _operationCoordinator.PlayAsync(
                        selectedProfile,
                        request,
                        packProgress,
                        gameProgress,
                        _gameLaunchCancellation.Token));

                if (result.ExitCode == 0)
                {
                    StatusText = WithLaunchMode("Minecraft завершён");
                }
                else
                {
                    StatusText = WithLaunchMode("Minecraft завершился с ошибкой");
                    ErrorText = $"Код завершения: {result.ExitCode}. Подробности записаны в лог.";
                }
            }
            catch (OperationCanceledException)
            {
                StatusText = WithLaunchMode("Операция отменена");
                ProgressDetails = string.Empty;
            }
            catch (PackSyncException exception)
            {
                _logger.Error(exception.Message, exception);
                StatusText = "Ошибка";
                ErrorText = exception.UserMessage;
            }
            catch (GameLaunchException exception)
            {
                _logger.Error(exception.Message, exception);
                StatusText = "Ошибка";
                ErrorText = exception.UserMessage;
            }
            catch (Exception exception)
            {
                _logger.Error("Unexpected game launch failure.", exception);
                StatusText = "Ошибка";
                ErrorText = "Не удалось подготовить или запустить Minecraft. Подробности записаны в лог.";
            }
            finally
            {
                _gameLaunchCancellation.Dispose();
                _gameLaunchCancellation = null;
                _activeLaunchMode = null;
                IsGamePreparing = false;
                IsGameRunning = false;
                IsProgressIndeterminate = true;
                PlayButtonText = "ИГРАТЬ";
                IsBusy = false;
            }
        }
    }

    private async Task RepairAsync()
    {
        ErrorText = null;
        if (_bootstrap is null || SelectedProfile is null)
        {
            ErrorText = "Сначала подключитесь к серверу и выберите игровую сборку.";
            return;
        }

        GameProfile selectedProfile = SelectedProfile;
        IsBusy = true;
        IsGamePreparing = true;
        IsGameRunning = false;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressDetails = string.Empty;
        _gameLaunchCancellation = new CancellationTokenSource();
        Progress<PackSyncProgress> progress = new(UpdatePackProgress);

        try
        {
            PackSyncResult result = await Task.Run(() =>
                _operationCoordinator.RepairAsync(
                    selectedProfile,
                    progress,
                    _gameLaunchCancellation.Token));
            if (result.DownloadedFiles == 0 && result.DeletedFiles == 0)
            {
                StatusText = "Файлы сборки уже исправны.";
            }
            else
            {
                StatusText = $"Восстановлено файлов: {result.DownloadedFiles}; удалено устаревших: {result.DeletedFiles}.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Проверка файлов отменена";
            ProgressDetails = string.Empty;
        }
        catch (PackSyncException exception)
        {
            _logger.Error(exception.Message, exception);
            StatusText = "Ошибка";
            ErrorText = exception.UserMessage;
        }
        catch (Exception exception)
        {
            _logger.Error("Unexpected pack repair failure.", exception);
            StatusText = "Ошибка";
            ErrorText = "Не удалось проверить файлы сборки. Подробности записаны в лог.";
        }
        finally
        {
            _gameLaunchCancellation.Dispose();
            _gameLaunchCancellation = null;
            IsGamePreparing = false;
            IsProgressIndeterminate = true;
            IsBusy = false;
        }
    }

    private void CancelGame()
    {
        if (!IsGamePreparing || _gameLaunchCancellation is null)
        {
            return;
        }

        StatusText = "Отмена операции...";
        CancelGameCommand.RaiseCanExecuteChanged();
        _gameLaunchCancellation.Cancel();
    }

    private void UpdateGameProgress(GameLaunchProgress progress)
    {
        StatusText = WithLaunchMode(GetFriendlyStatus(progress.Stage));
        if (progress.Percentage is double percentage)
        {
            IsProgressIndeterminate = false;
            ProgressValue = percentage;
        }
        else
        {
            IsProgressIndeterminate = progress.Stage is not GameLaunchStage.MinecraftStarted;
        }

        ProgressDetails = FormatProgressDetails(progress);

        if (progress.Stage == GameLaunchStage.MinecraftStarted)
        {
            IsGamePreparing = false;
            IsGameRunning = true;
            PlayButtonText = "MINECRAFT ЗАПУЩЕН";
            ProgressValue = 100;
        }
        else if (progress.Stage == GameLaunchStage.MinecraftExited)
        {
            IsGameRunning = false;
        }
    }

    private void UpdatePackProgress(PackSyncProgress progress)
    {
        StatusText = WithLaunchMode(GetFriendlyStatus(progress.Stage));
        if (progress.Percentage is double percentage)
        {
            IsProgressIndeterminate = false;
            ProgressValue = percentage;
        }
        else
        {
            IsProgressIndeterminate = true;
        }

        ProgressDetails = FormatProgressDetails(progress);
    }

    private static string FormatProgressDetails(GameLaunchProgress progress)
    {
        if (progress.TotalBytes > 0 && progress.CompletedBytes is long completedBytes)
        {
            return $"{FormatBytes(completedBytes)} / {FormatBytes(progress.TotalBytes.Value)}";
        }

        if (progress.TotalFiles > 0 && progress.CompletedFiles is int completedFiles)
        {
            return $"{completedFiles} / {progress.TotalFiles.Value} файлов";
        }

        return string.Empty;
    }

    private static string FormatProgressDetails(PackSyncProgress progress)
    {
        if (progress.TotalBytes > 0 && progress.CompletedBytes is long completedBytes)
        {
            string files = progress.TotalFiles > 0 && progress.CompletedFiles is int completedFiles
                ? $"{completedFiles} / {progress.TotalFiles.Value} файлов; "
                : string.Empty;
            return $"{files}{FormatBytes(completedBytes)} / {FormatBytes(progress.TotalBytes.Value)}";
        }

        return progress.TotalFiles > 0 && progress.CompletedFiles is int completed
            ? $"{completed} / {progress.TotalFiles.Value} файлов"
            : string.Empty;
    }

    private string WithLaunchMode(string status) => _activeLaunchMode switch
    {
        GameLaunchMode.Server => $"{status} — игра на сервере",
        GameLaunchMode.Singleplayer => $"{status} — одиночная игра",
        _ => status,
    };

    private static string GetFriendlyStatus(GameLaunchStage stage) => stage switch
    {
        GameLaunchStage.DownloadingMinecraft => "Загрузка Minecraft...",
        GameLaunchStage.StartingMinecraft => "Запуск Minecraft...",
        GameLaunchStage.MinecraftStarted => "Minecraft запущен",
        GameLaunchStage.MinecraftExited => "Minecraft завершён",
        GameLaunchStage.Error => "Ошибка",
        _ => "Подготовка Minecraft...",
    };

    private static string GetFriendlyStatus(PackSyncStage stage) => stage switch
    {
        PackSyncStage.FetchingManifest or PackSyncStage.DownloadingFiles => "Загрузка сборки...",
        PackSyncStage.ApplyingUpdate or PackSyncStage.RemovingObsoleteFiles => "Обновление файлов...",
        PackSyncStage.Complete => "Готово",
        _ => "Проверка файлов...",
    };

    private static string FormatBytes(long bytes) => $"{bytes / 1024d / 1024d:0.#} MB";

    private bool CanConnect() =>
        !IsBusy && ServerUrlNormalizer.TryNormalize(ServerUrl, out _, out _);

    private void ScheduleSettingsSave(GameProfile? profile = null)
    {
        if (!_settingsLoaded)
        {
            return;
        }

        _ = QueueLocalSettingsSaveAsync(profile);
    }

    private Task<bool> QueueLocalSettingsSaveAsync(GameProfile? profile = null)
    {
        string nickname = Nickname;
        int ramMb = RamMb;
        string? profileId = profile?.Id;
        string? profileServer = _bootstrap?.BootstrapUri.AbsoluteUri;
        long profileRevision = _settingsConnectionRevision;

        return QueueSettingsSaveAsync(() => new LauncherSettings
        {
            Nickname = nickname,
            RamMb = ramMb,
            ServerUrl = _settings.ServerUrl,
            // Merge with the server/profile pair that actually reached disk.
            // Only a selection from the still-current connection can change it.
            SelectedProfileId = profileId is not null &&
                profileServer is not null &&
                profileServer == _settings.ServerUrl &&
                profileRevision == _settingsConnectionRevision
                    ? profileId
                    : _settings.SelectedProfileId,
        });
    }

    public async Task<bool> FlushSettingsAsync()
    {
        if (!_settingsLoaded)
        {
            ErrorText = "Настройки ещё не загружены. Дождитесь завершения запуска.";
            return false;
        }

        Task<bool> pending = QueueLocalSettingsSaveAsync();
        while (true)
        {
            bool saved = await pending;
            if (ReferenceEquals(pending, _pendingSettingsSave))
            {
                return saved;
            }

            pending = _pendingSettingsSave;
        }
    }

    private Task<bool> QueueSettingsSaveAsync(Func<LauncherSettings> createSettings, bool confirmsServer = false)
    {
        _pendingSettingsSave = SaveQueuedSettingsAsync(_pendingSettingsSave, createSettings, confirmsServer);
        return _pendingSettingsSave;
    }

    private async Task<bool> SaveQueuedSettingsAsync(
        Task<bool> previous,
        Func<LauncherSettings> createSettings,
        bool confirmsServer)
    {
        await previous;
        try
        {
            LauncherSettings settings = createSettings();
            await _settingsStore.SaveAsync(settings);
            _settings = settings;
            if (confirmsServer)
            {
                _settingsConnectionRevision++;
            }

            if (ErrorText == SettingsSaveError)
            {
                ErrorText = null;
            }

            return true;
        }
        catch (Exception exception)
        {
            ErrorText = SettingsSaveError;
            try
            {
                _logger.Error("Could not save launcher settings.", exception);
            }
            catch (Exception)
            {
                // Logging may use the same unavailable disk. Keep the visible
                // failure and allow a later save/close attempt to retry safely.
            }

            return false;
        }
    }

    private static GameProfile SelectProfile(
        IReadOnlyList<GameProfile> profiles,
        string? defaultProfileId,
        string? savedProfileId) =>
        FindProfile(profiles, savedProfileId) ??
        FindProfile(profiles, defaultProfileId) ??
        profiles[0];

    private static GameProfile? FindProfile(IReadOnlyList<GameProfile> profiles, string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : profiles.FirstOrDefault(profile => profile.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
