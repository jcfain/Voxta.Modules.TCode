using Microsoft.Extensions.Logging;
using Voxta.Model.Shared;
using Voxta.Modules.TCode.Services;

namespace Voxta.Modules.TCode.Helper;

/// <summary>
/// Single source of truth for the TCode stroke channel schema, shared by the
/// tool-calling path and the action-inference fallback so the two can never
/// drift apart again.
/// </summary>
/// <remarks>
/// The tool-calling version is the canonical one: every argument is optional
/// (the service fills sensible defaults for anything omitted, which is what
/// lets the model change a channel's speed or phase without re-stating the
/// range) and motion channels include a phase argument. The action-inference
/// fallback previously carried a stale copy that required range+position and
/// had no phase, which both blocked secondary channels from moving and left
/// the fallback unable to interlock channels. Both paths now build from here.
/// </remarks>
public static class TCodeChannelSchema
{
    /// <summary>
    /// Build the stroke argument schema dynamically from the selected device's
    /// channels. Emits Range/Position/Speed/Phase for non-switch channels and
    /// Position only for switch channels, using the exact same key names that
    /// <see cref="TCodeService.HandleStroke"/> looks up.
    /// </summary>
    public static FunctionArgumentDefinition[] BuildChannelArguments(
        TCodeService tCodeService,
        ILogger logger
    )
    {
        var arguments = new List<FunctionArgumentDefinition>();

        try
        {
            // Use the LIVE channel map so the schema matches the settings that
            // HandleStroke/UpdateTCode actually apply (a throwaway Device copy
            // would default every channel to Enabled and offer phantom channels).
            foreach (var channelKV in tCodeService.GetChannels())
            {
                var channel = channelKV.Value;
                if (!channel.Enabled)
                    continue;

                // Switch channels only have position
                if (channel.IsSwitch)
                {
                    arguments.Add(new FunctionArgumentDefinition
                    {
                        Name = channel.PositionName,
                        Description = $"{channel.PositionDescription} (0-100).",
                        Type = FunctionArgumentType.Integer,
                        Required = false,
                    });
                    continue;
                }

                // Regular channels have range, position, speed, and phase
                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.RangeName,
                    Description = $"{channel.RangeDescription} (0-100).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });

                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.PositionName,
                    Description = $"{channel.PositionDescription} (0-100). Optional: omit it to keep oscillating around the channel's last position (or the center, 50, if it has never moved).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });

                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.SpeedName,
                    Description = $"{channel.SpeedDescription} (0-100).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });

                arguments.Add(new FunctionArgumentDefinition
                {
                    Name = channel.PhaseName,
                    Description = $"{channel.PhaseDescription} (0-100).",
                    Type = FunctionArgumentType.Integer,
                    Required = false,
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not build dynamic channel arguments; using empty schema.");
        }

        return [.. arguments];
    }
}