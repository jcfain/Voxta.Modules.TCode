using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.Helper;

/// <summary>
/// Shared stroke-argument parsing, used by both the tool-calling path and the
/// action-inference fallback. The two invocation modes deliver channel values
/// through different carriers (a JSON object for tools, flat name/value pairs
/// for action inference), but the rule for which channels to move is identical,
/// so it lives here once and each path supplies only a value getter.
/// </summary>
public static class TCodeStrokeArguments
{
    /// <summary>
    /// Build the stroke argument dictionary from the selected device's channels.
    /// For each enabled channel, any of range/position/speed/phase that the
    /// carrier provides (as a valid integer) is included; a channel is moved if
    /// it contributes at least one value. Switch channels (vibe, lube) only have
    /// a position. The service fills sensible defaults for anything omitted.
    /// </summary>
    /// <param name="tCodeService">Source of the live channel map.</param>
    /// <param name="tryGetValidatedInt">
    /// Returns the raw string value for an argument name when it is present and
    /// parses as an integer, or null otherwise. Each path supplies its own
    /// carrier-specific getter.
    /// </param>
    /// <param name="movedChannels">Full names of the channels that will move.</param>
    public static Dictionary<string, string> ParseStrokeArguments(
        TCodeService tCodeService,
        Func<string, string?> tryGetValidatedInt,
        out List<string> movedChannels
    )
    {
        var strokeArgs = new Dictionary<string, string>();
        var moved = new List<string>();

        foreach (var channelKV in tCodeService.GetChannels())
        {
            var channel = channelKV.Value;
            if (!channel.Enabled)
                continue;

            // Switch channels only have position
            if (channel.IsSwitch)
            {
                var switchPos = tryGetValidatedInt(channel.PositionName);
                if (switchPos != null)
                {
                    strokeArgs[channel.PositionName] = switchPos;
                    moved.Add(channel.FullName);
                }
                continue;
            }

            // Regular channels have range, position, speed, and phase. Include
            // the channel if ANY parameter is provided — the service fills in
            // sensible defaults (last range, center position, etc.) for anything
            // omitted, so a channel can be driven by just range + speed, or have
            // only its speed or phase changed without re-stating the range.
            bool hasAny = false;
            var range = tryGetValidatedInt(channel.RangeName);
            if (range != null)
            {
                strokeArgs[channel.RangeName] = range;
                hasAny = true;
            }
            var position = tryGetValidatedInt(channel.PositionName);
            if (position != null)
            {
                strokeArgs[channel.PositionName] = position;
                hasAny = true;
            }
            var speed = tryGetValidatedInt(channel.SpeedName);
            if (speed != null)
            {
                strokeArgs[channel.SpeedName] = speed;
                hasAny = true;
            }
            var phase = tryGetValidatedInt(channel.PhaseName);
            if (phase != null)
            {
                strokeArgs[channel.PhaseName] = phase;
                hasAny = true;
            }
            if (hasAny)
                moved.Add(channel.FullName);
        }

        movedChannels = moved;
        return strokeArgs;
    }
}