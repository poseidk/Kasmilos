using System.IO;
using Kasmilos.Shared;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Kasmilos.UiAgent.Services;

/// <summary>Характер синтезированного эффекта, который звучит перед озвучкой.</summary>
public enum AlertChime
{
    /// <summary>Мягкий двухнотный сигнал (60 / 15 / 5 минут, старт игры).</summary>
    Soft,

    /// <summary>Тревожный сигнал (последняя минута, период блокировки).</summary>
    Urgent,

    /// <summary>Финальный нисходящий сигнал (лимит исчерпан).</summary>
    Final
}

/// <summary>Активное устройство вывода WASAPI для выбора в настройках.</summary>
public sealed record AudioRenderDevice(string Id, string FriendlyName);

/// <summary>
/// Звуковые оповещения напрямую через WASAPI.
/// Основное устройство: Mute снимается, громкость выставляется по настройке (по умолчанию 25 %),
/// после сигнала исходные Mute и громкость восстанавливаются в <c>finally</c>.
/// Дополнительное устройство (наушники) звучит одновременно с основным и приглушается на 30 %;
/// если наушники замьючены, звук на них не воспроизводится и Mute не снимается.
/// Для каждого устройства независимо выбирается режим оповещения:
/// «Голос и звук» (сигнал + речевой файл), «Звук» (только сигнал) или «Нет» (тишина).
/// </summary>
// NAudio 3.x помечает WasapiOut устаревшим в пользу WasapiPlayerBuilder,
// но контракт проекта фиксирует именно WasapiOut с общей сессией и latency 100 мс.
#pragma warning disable CS0618
public sealed class RealtekAudioNotifier : IDisposable
{
    private const int SampleRate = 44100;
    private const int Channels = 2;
    private const int SafetyTimeoutMs = 15000;
    private const int ChimeGapMs = 120;
    private const float SecondaryVolumeFactor = 0.70f;
    private const string UnavailableNote = "Воспроизведение недоступно: оповещатель занят или освобожден";

    private static readonly WaveFormat AlertFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);

    private readonly SemaphoreSlim _signalGate = new(1, 1);
    private readonly UiSettingsStore _settingsStore;
    private bool _disposed;

    public RealtekAudioNotifier(UiSettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    /// <summary>
    /// Источник настроек оповещения. Задается UI, чтобы passive-симуляция использовала
    /// временное состояние, а не реальный ui-settings.json.
    /// </summary>
    public Func<UiSettings>? SettingsProvider { get; set; }

    /// <summary>Устройство, использованное последним сигналом (для UI/диагностики).</summary>
    public string? LastDeviceName { get; private set; }

    /// <summary>Все активные устройства вывода WASAPI для выбора основного и дополнительного.</summary>
    public IReadOnlyList<AudioRenderDevice> GetActiveRenderDevices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            var devices = new List<AudioRenderDevice>();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    devices.Add(new AudioRenderDevice(device.ID, device.FriendlyName));
                }
            }

            return devices;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Текущее системное устройство вывода по умолчанию: Multimedia, затем Console,
    /// затем первое активное устройство.
    /// </summary>
    public AudioRenderDevice? GetDefaultRenderDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = TryGetDefaultAudioEndpoint(enumerator);

            if (device is null)
            {
                foreach (var candidate in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    device = candidate;
                    break;
                }
            }

            using (device)
            {
                return device is null ? null : new AudioRenderDevice(device.ID, device.FriendlyName);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Озвучивает событие из <see cref="AlertKinds"/> на основном устройстве и, если выбрано,
    /// дублирует его на наушники. Возвращает признак воспроизведения, имена устройств и пояснение.
    /// </summary>
    public async Task<(bool Played, string DeviceName, string? Note)> PlayAlertAsync(
        string kind,
        CancellationToken ct = default)
    {
        try
        {
            await _signalGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return (false, string.Empty, UnavailableNote);
        }
        catch (OperationCanceledException)
        {
            return (false, string.Empty, "Воспроизведение отменено");
        }

        try
        {
            // Весь COM/WASAPI-код выполняется на MTA-потоке пула, а не на UI-потоке WPF.
            return await Task.Run(() => PlayCore(kind), ct).ConfigureAwait(false);
        }
        finally
        {
            if (!_disposed)
            {
                _signalGate.Release();
            }
        }
    }

    private (bool Played, string DeviceName, string? Note) PlayCore(string kind)
    {
        var settings = SettingsProvider?.Invoke() ?? _settingsStore.Current;
        var primaryMode = settings.PrimaryAlertMode;
        var secondaryMode = settings.SecondaryAlertMode;
        var primaryVolume = Math.Clamp(
            settings.PrimaryVolumePercent,
            UiSettingsStore.MinVolumePercent,
            UiSettingsStore.MaxVolumePercent) / 100f;

        var (chime, clipFile) = ResolveSound(kind);
        var chimeSamples = RenderChime(chime);

        MMDevice? primary = null;
        MMDevice? secondary = null;

        try
        {
            using (var enumerator = new MMDeviceEnumerator())
            {
                var primaryDisabled = UiSettingsStore.IsDisabledDeviceId(settings.PrimaryDeviceId);

                if (!primaryDisabled)
                {
                    primary = FindPrimaryDevice(enumerator, settings.PrimaryDeviceId);
                    if (primary is null)
                    {
                        return (false, string.Empty, "Не найдено ни одного активного устройства вывода");
                    }
                }

                var secondaryDeviceId = string.IsNullOrWhiteSpace(settings.SecondaryDeviceId)
                    || UiSettingsStore.IsDisabledDeviceId(settings.SecondaryDeviceId)
                        ? null
                        : settings.SecondaryDeviceId;

                if (secondaryDeviceId is not null
                    && (string.Equals(secondaryDeviceId, settings.PrimaryDeviceId, StringComparison.OrdinalIgnoreCase)
                        || (primary is not null
                            && string.Equals(secondaryDeviceId, primary.ID, StringComparison.OrdinalIgnoreCase))))
                {
                    secondaryDeviceId = null;
                }

                if (secondaryDeviceId is not null)
                {
                    secondary = TryFindDeviceById(enumerator, secondaryDeviceId);
                }
            }

            var playOnPrimary = primary is not null && primaryMode != AudioAlertMode.None;
            var playOnSecondary = secondary is not null && secondaryMode != AudioAlertMode.None;

            if (!playOnPrimary && !playOnSecondary)
            {
                return (false, string.Empty, "Оповещения отключены в настройках звука");
            }

            if (playOnPrimary)
            {
                LastDeviceName = primary!.FriendlyName;
            }

            var primaryClip = primaryMode == AudioAlertMode.VoiceAndSound ? clipFile : null;
            var secondaryClip = secondaryMode == AudioAlertMode.VoiceAndSound ? clipFile : null;

            Task<DevicePlaybackResult>? primaryTask = playOnPrimary
                ? Task.Run(() => PlayOnDevice(primary!, chimeSamples, primaryClip, primaryVolume, isSecondary: false))
                : null;

            Task<DevicePlaybackResult>? secondaryTask = playOnSecondary
                ? Task.Run(() => PlayOnDevice(secondary!, chimeSamples, secondaryClip, primaryVolume, isSecondary: true))
                : null;

            var primaryResult = primaryTask?.GetAwaiter().GetResult();
            var secondaryResult = secondaryTask?.GetAwaiter().GetResult();

            var notes = new List<string>();
            var deviceNames = new List<string>();

            if (primaryResult is { } primaryPlayback)
            {
                AppendPlaybackReport(primaryPlayback, notes, deviceNames);
            }

            if (secondaryResult is { } secondaryPlayback)
            {
                AppendPlaybackReport(secondaryPlayback, notes, deviceNames);
            }

            return (
                primaryResult?.Played == true || secondaryResult?.Played == true,
                string.Join(" + ", deviceNames),
                notes.Count == 0 ? null : string.Join(" · ", notes));
        }
        catch (Exception ex)
        {
            return (false, primary?.FriendlyName ?? string.Empty, ex.Message);
        }
        finally
        {
            primary?.Dispose();
            secondary?.Dispose();
        }
    }

    private static void AppendPlaybackReport(
        DevicePlaybackResult result,
        List<string> notes,
        List<string> deviceNames)
    {
        if (result.DeviceName.Length > 0)
        {
            deviceNames.Add(result.DeviceName);
        }

        if (result.Note is { Length: > 0 } note)
        {
            notes.Add(note);
        }
    }

    private DevicePlaybackResult PlayOnDevice(
        MMDevice device,
        float[] chimeSamples,
        string? clipFile,
        float primaryVolume,
        bool isSecondary)
    {
        var deviceName = device.FriendlyName;
        WasapiOut? output = null;
        var readers = new List<IDisposable>();

        var volumeCaptured = false;
        var previousMuted = false;
        var previousVolume = 0f;
        string? note = null;

        try
        {
            var volume = device.AudioEndpointVolume;

            // Выключенные наушники не трогаем: Mute не снимаем и звук не проигрываем.
            if (isSecondary && volume.Mute)
            {
                return new DevicePlaybackResult(false, deviceName, "наушники выключены - дублирование пропущено");
            }

            previousMuted = volume.Mute;
            previousVolume = volume.MasterVolumeLevelScalar;
            volumeCaptured = true;

            if (isSecondary)
            {
                volume.MasterVolumeLevelScalar = Math.Clamp(previousVolume * SecondaryVolumeFactor, 0f, 1f);
            }
            else
            {
                volume.Mute = false;
                volume.MasterVolumeLevelScalar = primaryVolume;
            }

            var sequence = new List<ISampleProvider>
            {
                new ArraySampleProvider(chimeSamples, AlertFormat)
            };

            if (clipFile is not null)
            {
                var clip = TryLoadClip(clipFile, readers, ref note);
                if (clip is not null)
                {
                    sequence.Add(clip);
                }
            }

            var engine = new ConcatenatingSampleProvider(sequence);
            var waveProvider = new SampleToWaveProvider(engine);

            output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, latency: 100);

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, e) => completion.TrySetResult(e.Exception is null);

            output.Init(waveProvider);
            output.Play();

            if (!completion.Task.Wait(SafetyTimeoutMs))
            {
                return new DevicePlaybackResult(false, deviceName, "таймаут воспроизведения сигнала");
            }

            return completion.Task.Result
                ? new DevicePlaybackResult(true, deviceName, note)
                : new DevicePlaybackResult(false, deviceName, note ?? "воспроизведение прервано ошибкой устройства");
        }
        catch (Exception ex)
        {
            return new DevicePlaybackResult(false, deviceName, note ?? ex.Message);
        }
        finally
        {
            try
            {
                output?.Stop();
            }
            catch (Exception)
            {
                // устройство могло исчезнуть - восстановление громкости ниже все равно нужно
            }

            output?.Dispose();

            foreach (var reader in readers)
            {
                try
                {
                    reader.Dispose();
                }
                catch (Exception)
                {
                    // поток уже закрыт
                }
            }

            if (volumeCaptured)
            {
                try
                {
                    var volume = device.AudioEndpointVolume;
                    volume.MasterVolumeLevelScalar = previousVolume;
                    volume.Mute = previousMuted;
                }
                catch (Exception)
                {
                    // устройство отключилось: восстанавливать нечего
                }
            }
        }
    }

    /// <summary>Набор из chime и (опционально) mp3 для каждого вида оповещения.</summary>
    private static (AlertChime Chime, string? ClipFile) ResolveSound(string kind) => kind switch
    {
        AlertKinds.Warn60 => (AlertChime.Soft, ExistsInAudioFolder("60mins.mp3") ? "60mins.mp3" : null),
        AlertKinds.Warn15 => (AlertChime.Soft, "15mins.mp3"),
        AlertKinds.Warn5 => (AlertChime.Soft, "5mins.mp3"),
        AlertKinds.Warn1Min => (AlertChime.Urgent, "1min.mp3"),
        AlertKinds.LimitReached => (AlertChime.Final, "0mins.mp3"),
        AlertKinds.PeriodBlocked => (AlertChime.Urgent, null),
        _ => (AlertChime.Soft, null)
    };

    private static string AudioFolder => Path.Combine(AppContext.BaseDirectory, "Assets", "Audio");

    private static bool ExistsInAudioFolder(string fileName) => File.Exists(Path.Combine(AudioFolder, fileName));

    /// <summary>
    /// Открывает MP3 и приводит его к 44100 Hz Stereo IEEE Float. Ошибка чтения не ломает оповещение:
    /// тогда играет только chime, а причина попадает в <paramref name="note"/>.
    /// </summary>
    private static ISampleProvider? TryLoadClip(string fileName, List<IDisposable> readers, ref string? note)
    {
        var path = Path.Combine(AudioFolder, fileName);
        if (!File.Exists(path))
        {
            note = $"файл {fileName} не найден - воспроизведен только сигнал";
            return null;
        }

        AudioFileReader? reader = null;
        try
        {
            reader = new AudioFileReader(path);
            ISampleProvider provider = reader;

            switch (provider.WaveFormat.Channels)
            {
                case 1:
                    provider = new MonoToStereoSampleProvider(provider);
                    break;
                case Channels:
                    break;
                default:
                    reader.Dispose();
                    note = $"файл {fileName} имеет {provider.WaveFormat.Channels} канала - воспроизведен только сигнал";
                    return null;
            }

            if (provider.WaveFormat.SampleRate != SampleRate)
            {
                provider = new WdlResamplingSampleProvider(provider, SampleRate);
            }

            readers.Add(reader);
            return provider;
        }
        catch (Exception)
        {
            reader?.Dispose();
            note = $"файл {fileName} не читается - воспроизведен только сигнал";
            return null;
        }
    }

    /// <summary>
    /// Основное устройство: выбранное в настройках, иначе системное устройство вывода по умолчанию,
    /// иначе первое активное.
    /// </summary>
    private static MMDevice? FindPrimaryDevice(MMDeviceEnumerator enumerator, string preferredId)
    {
        MMDevice? selected = null;
        var devices = new List<MMDevice>();

        try
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                devices.Add(device);
            }

            if (!string.IsNullOrWhiteSpace(preferredId))
            {
                selected = devices.FirstOrDefault(
                    d => string.Equals(d.ID, preferredId, StringComparison.OrdinalIgnoreCase));
            }

            selected ??= TryGetDefaultAudioEndpoint(enumerator);
            selected ??= devices.FirstOrDefault();

            return selected;
        }
        finally
        {
            foreach (var device in devices)
            {
                if (!ReferenceEquals(device, selected))
                {
                    device.Dispose();
                }
            }
        }
    }

    private static MMDevice? TryGetDefaultAudioEndpoint(MMDeviceEnumerator enumerator)
    {
        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch (Exception)
        {
            // нет устройства Multimedia - пробуем Console и первое активное
        }

        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static MMDevice? TryFindDeviceById(MMDeviceEnumerator enumerator, string id)
    {
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            if (string.Equals(device.ID, id, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }

            device.Dispose();
        }

        return null;
    }

    /// <summary>
    /// Синтезирует стерео-сигнал IEEE Float 44100 Hz: мягкий chime (0.35-0.5 с) и пауза 120 мс.
    /// </summary>
    private static float[] RenderChime(AlertChime chime)
    {
        (double Frequency, double Amplitude, int OffsetMs, int DurationMs)[] notes = chime switch
        {
            AlertChime.Urgent =>
            [
                (1046.5, 0.30, 0, 140),
                (1318.5, 0.30, 150, 140),
                (1568.0, 0.32, 300, 160)
            ],
            AlertChime.Final =>
            [
                (784.0, 0.28, 0, 170),
                (622.3, 0.28, 150, 170),
                (523.3, 0.30, 300, 170)
            ],
            _ =>
            [
                (659.3, 0.22, 0, 200),
                (987.8, 0.24, 130, 260)
            ]
        };

        var totalMs = notes.Max(n => n.OffsetMs + n.DurationMs) + 40 + ChimeGapMs;
        var samples = new float[SampleRate * totalMs / 1000 * Channels];

        foreach (var note in notes)
        {
            var start = SampleRate * note.OffsetMs / 1000;
            var count = SampleRate * note.DurationMs / 1000;

            for (var i = 0; i < count; i++)
            {
                var time = (double)i / SampleRate;
                var value = (Math.Sin(2 * Math.PI * note.Frequency * time)
                    + 0.25 * Math.Sin(4 * Math.PI * note.Frequency * time)) * note.Amplitude * Decay(i, count);

                var index = (start + i) * Channels;
                var sample = (float)value;
                samples[index] += sample;
                samples[index + 1] += sample;
            }
        }

        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = Math.Clamp(samples[i], -0.95f, 0.95f);
        }

        return samples;
    }

    private static double Decay(int index, int count)
    {
        if (count <= 2)
        {
            return 1.0;
        }

        var attack = Math.Max(1, SampleRate * 6 / 1000);
        var release = Math.Max(1, Math.Min(count / 2, SampleRate * 30 / 1000));
        var progress = (double)index / count;

        var gain = Math.Exp(-2.6 * progress);
        if (index < attack)
        {
            gain *= (double)index / attack;
        }

        if (index >= count - release)
        {
            gain *= (double)(count - index) / release;
        }

        return gain;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _signalGate.Dispose();
    }

    private sealed record DevicePlaybackResult(bool Played, string DeviceName, string? Note);

    /// <summary>Буфер PCM в памяти как <see cref="ISampleProvider"/>; после конца данных отдает 0.</summary>
    private sealed class ArraySampleProvider(float[] samples, WaveFormat format) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat { get; } = format;

        public int Read(Span<float> buffer)
        {
            var available = Math.Min(buffer.Length, samples.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            samples.AsSpan(_position, available).CopyTo(buffer);
            _position += available;
            return available;
        }
    }
}
