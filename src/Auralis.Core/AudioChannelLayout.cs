namespace Auralis.Core;

/// <summary>Migrates explicit channel mappings while preserving the overlapping speaker channels.</summary>
public static class AudioChannelLayout
{
    public static void ChangeChannelCount(MixerConfiguration configuration, int channels)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (channels is not (2 or 4 or 6 or 8)) throw new ArgumentOutOfRangeException(nameof(channels));
        int previous = configuration.ChannelsPerStrip;
        if (previous == channels) return;
        foreach (var route in configuration.Routes)
        {
            if (route.ChannelMap is { } map)
                route.ChannelMap = Enumerable.Range(0, channels).Select(destination => destination < map.Count
                    ? map[destination] < channels ? map[destination] : -1
                    : destination).ToList();
            if (route.ChannelMatrix is { } matrix)
            {
                var resized = new float[channels * channels];
                for (int destination = 0; destination < channels; destination++)
                    for (int source = 0; source < channels; source++)
                        resized[destination * channels + source] = destination < previous && source < previous && destination * previous + source < matrix.Count
                            ? matrix[destination * previous + source]
                            : destination == source && destination >= previous ? 1 : 0;
                route.ChannelMatrix = resized.ToList();
            }
        }
        configuration.ChannelsPerStrip = channels;
    }
}
