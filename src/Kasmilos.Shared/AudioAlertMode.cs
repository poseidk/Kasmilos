using System.Text.Json.Serialization;

namespace Kasmilos.Shared;

/// <summary>
/// Alert mode for an output device: voice with a sound, sound only,
/// or no alerts on this device.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AudioAlertMode>))]
public enum AudioAlertMode
{
    /// <summary>Sound plus a voice clip from <c>Assets/Audio</c>.</summary>
    VoiceAndSound = 0,

    /// <summary>Sound only, no voice clips.</summary>
    SoundOnly = 1,

    /// <summary>This device stays silent for alerts.</summary>
    None = 2
}
