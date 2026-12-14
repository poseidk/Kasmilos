using System.Text.Json.Serialization;

namespace Kasmilos.Shared;

/// <summary>
/// Режим оповещения для устройства вывода: голос вместе со звуковым сигналом,
/// только звуковой сигнал или полное отключение оповещений на этом устройстве.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AudioAlertMode>))]
public enum AudioAlertMode
{
    /// <summary>Звуковой сигнал и речевой файл из <c>Assets/Audio</c>.</summary>
    VoiceAndSound = 0,

    /// <summary>Только звуковой сигнал, без речевых файлов.</summary>
    SoundOnly = 1,

    /// <summary>Устройство не озвучивает оповещения.</summary>
    None = 2
}
