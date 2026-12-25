using System.ComponentModel.DataAnnotations;

namespace Voxta.Modules.TCode.Models
{
    public enum ChannelID
    {
        Stroke,
        Surge,
        Sway,
        Twist,
        Roll,
        Pitch,
        SuckManual,
        SuckLevel,
        Lube,
        Vibe1,
        Vibe2
    }

    // const Channel Stroke = {"L0", "Stroke", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Surge = {"L1", "Surge", false, true, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Sway = {"L2", "Sway", false, true, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Twist = {"R0", "Twist", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Roll = {"R1", "Roll", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Pitch = {"R2", "Pitch", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Vibe1 = {"V0", "Vibe 1", true, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Vibe2 = {"V1", "Vibe 2", true, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Vibe3 = {"V2", "Vibe 3", true, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Vibe4 = {"V3", "Vibe 4", true, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel SuckManual = {"A0", "Suck manual", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel SuckLevel = {"A1", "Suck level", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};
    // const Channel Lube = {"A2", "Lube", true, false, TCODE_MIN, TCODE_MIN, TCODE_MAX};
    // const Channel Squeeze = {"A3", "Squeeze", false, false, TCODE_MIN, TCODE_MID, TCODE_MAX};

    public class ChannelDefault
    {
        public static bool UseStreaming = false;
        public static readonly string SpeedDescription = "**Channel Parameter Speed:** When {{{{char}}}} wants to change the rate of the {0}. Higher numbers is a more intense {0}. The value 0 means stop the {0} where it currently is. It can be a number {1}-{2}.";
        public static readonly string RangeDescription = "**Channel Parameter Range:** The oscillation range of the {0} — how far it sweeps back and forth around the position. It can be a number {1}-{2}. A range of 0 means NO oscillation: the {0} simply moves to the position and holds there (this is how you hold the {0} at a specific spot).";
        public static readonly string PositionDescription = "**Channel Parameter Position:** The center position of the {0} range — where the {0} sits when it is not oscillating, and the midpoint it sweeps around when it is. It can be a number {1}-{2}. Set a high position to hold the {0} toward one end, a low position toward the other.";
        public static readonly string SpeedName = "{0}Speed";
        public static readonly string RangeName = "{0}Range";
        public static readonly string PositionName= "{0}Position";
        public static readonly string PhaseName = "{0}Phase";
        public static readonly string PhaseDescription = "**Channel Parameter Phase:** 0 = the {0} runs on its own speed, independent of the stroke (its Speed parameter applies). Any other value locks the {0} to the stroke's rhythm — its Speed is then ignored and the phase value is where its oscillation sits relative to the stroke's cycle: 25 = a quarter cycle behind, 50 = exactly opposite (peaks when the stroke is at its middle), 75 = three quarters behind. It can be a number 0-100.";
        public static readonly int TCodeMin = 0;
        public static readonly int TCodeMax = 9999;
        public static readonly Channel Stroke = new()
        {
            Name = ChannelName.Stroke, 
            FullName = "stroke", 
            SpeedPercentage = Tuple.Create(0, 100),
            PositionPercentage = Tuple.Create(10, 90), 
            PositionDescription = "**Channel Parameter Position:** Back and forth linear movment along the shaft of the penis. The offset of the {0} range. Where higher numbers is the head or tip of the penis and lower numbers is the base of the penis. It can be a number {1}-{2}. This is also where the stroke sits when the range is 0 (held at a spot) — a high position holds it near the head/tip, a low position near the base.",
            RangePercentage = Tuple.Create(0, 100), 
            RangeDescription = "**Channel Parameter Range:** The oscillation range of the {0}. When {{{{char}}}} wants to stroke the penis of {{{{user}}}}. This value is how long the stroke is. Larger numbers, the longer the stroke. This value is relative to the position value. It can be a number {1}-{2}. A range of 0 means NO stroking: the {0} simply moves to the position and holds there — use this to hold the stroke at a specific spot (e.g. held at the top) while other channels move.",
        };
        public static readonly Channel Surge = new()
        {
            Name = ChannelName.Surge, 
            FullName = "surge",
            SpeedPercentage = Tuple.Create(0, 100),
            PositionPercentage = Tuple.Create(10, 90),
            PositionDescription = "**Channel Parameter Position:** Up and down linear movement purpendicular relative to the users penis orientation. The offset center position of the {0} range. This value will oscillate in the specified range if the speed is greater than 0. The larger the number, the farther away from {{{{user}}}} head the device will go. It can be a number {1}-{2}.",
            RangePercentage = Tuple.Create(0, 100),
            RangeDescription = "**Channel Parameter Range:** The oscillation range of the {0}. This value moves the stoker away and toward {{{{ user }}}} in a latteral motion. It can be a number {1}-{2}. A range of 0 means NO oscillation: the channel simply moves to the position and holds there (this is how you hold it at a specific spot)."
        };
        public static readonly Channel Sway = new()
        {
            Name = ChannelName.Sway, 
            FullName = "sway",
            SpeedPercentage = Tuple.Create(0, 100),
            PositionPercentage = Tuple.Create(10, 90),
            PositionDescription = "**Channel Parameter Position:** Left and right linear movement purpendicular relative to the users penis orientation. The offset center position of the {0} range. This value will oscillate in the specified range if the speed is greater than 0. The larger the number, the farther to the left of {{{{user}}}} of users face the device will go. It can be a number {1}-{2}.",
            RangePercentage = Tuple.Create(0, 100),
            RangeDescription = "**Channel Parameter Range:** The oscillation range of the {0}. This value moves side to side in a latteral motion. It can be a number {1}-{2}. A range of 0 means NO oscillation: the channel simply moves to the position and holds there (this is how you hold it at a specific spot)."
        };
        public static readonly Channel Twist = new()
        {
            Name = ChannelName.Twist, 
            FullName = "twist",
            SpeedPercentage = Tuple.Create(0, 100),
            PositionPercentage = Tuple.Create(10, 90),
            RangePercentage = Tuple.Create(0, 100),
            RangeDescription = "**Channel Parameter Range:** Rotation movement yaw around the shaft of the penis. The range of the {0}. This value moves around or yaw in a rotating motion. It can be a number {1}-{2}. A range of 0 means NO oscillation: the channel simply moves to the position and holds there (this is how you hold it at a specific spot)."
        };
        public static readonly Channel Roll = new()
        {
            Name = ChannelName.Roll, 
            FullName = "roll",
            SpeedPercentage = Tuple.Create(0, 100),
            PositionPercentage = Tuple.Create(10, 90),
            RangePercentage = Tuple.Create(0, 100),
            RangeDescription = "**Channel Parameter Range:** Left and right rotation movement. The range of the {0}. This value rocks side to side in a rotating motion. It can be a number {1}-{2}. A range of 0 means NO oscillation: the channel simply moves to the position and holds there (this is how you hold it at a specific spot)."
        };
        public static readonly Channel Pitch = new()
        {
            Name = ChannelName.Pitch, 
            FullName = "pitch",
            SpeedPercentage = Tuple.Create(0, 100),
            PositionPercentage = Tuple.Create(10, 90),
            RangePercentage = Tuple.Create(0, 100),
            RangeDescription = "**Channel Parameter Range:** Rotation movement leaning toward and from the users head. The range of the {0}. This value rocks toward and away in a rotating motion. It can be a number {1}-{2}. A range of 0 means NO oscillation: the channel simply moves to the position and holds there (this is how you hold it at a specific spot)."
        };
        public static readonly Channel Suck = new()
        {
            Name = ChannelName.SuckLevel, 
            FullName = "suck",
            PositionPercentage =  Tuple.Create(0, 100)
        };        
        public static readonly Channel Lube = new()
        {
            Name = ChannelName.Lube, 
            FullName = "lube",
            PositionPercentage = Tuple.Create(0, 100),
            IsSwitch = true
        };
        public static readonly Channel Vibe1 = new()
        {
            Name = ChannelName.Vibe1, 
            FullName = "vibrator number 1",
            PositionPercentage = Tuple.Create(0, 100),
            PositionDescription = "**Channel Parameter Position:** The intensity of the first vibrator. It can be a number {1}-{2}. A value less than 30 turns the vibrator off", 
            IsSwitch = true
        };
        public static readonly Channel Vibe2 = new()
        {
            Name = ChannelName.Vibe2, 
            FullName = "vibrator number 2",
            PositionPercentage = Tuple.Create(0, 100),
            PositionDescription = "**Channel Parameter Position:** The intensity of the second vibrator. It can be a number {1}-{2}. A value less than 30 turns the vibrator off", 
            IsSwitch = true
        };
    }
    public class ChannelName
    {
        public static readonly string Stroke = "L0";
        public static readonly string Surge = "L1";
        public static readonly string Sway = "L2";
        public static readonly string Twist = "R0";
        public static readonly string Roll = "R1";
        public static readonly string Pitch = "R2";
        public static readonly string SuckManual = "A0";
        public static readonly string SuckLevel = "A1";
        public static readonly string Lube = "A2";
        public static readonly string Vibe1 = "V1";
        public static readonly string Vibe2 = "V2";
        // public static readonly string Vibe3 = "V3";
        // public static readonly string Vibe4 = "V4";
        public static readonly Dictionary<ChannelID, string> Map = new(){
            {ChannelID.Stroke, ChannelName.Stroke},
            {ChannelID.Surge, ChannelName.Surge},
            {ChannelID.Sway, ChannelName.Sway},
            {ChannelID.Twist, ChannelName.Twist},
            {ChannelID.Roll, ChannelName.Roll},
            {ChannelID.Pitch, ChannelName.Pitch},
            {ChannelID.SuckManual, ChannelName.SuckManual},
            {ChannelID.SuckLevel, ChannelName.SuckLevel},
            {ChannelID.Lube, ChannelName.Lube},
            {ChannelID.Vibe1, ChannelName.Vibe1},
            {ChannelID.Vibe2, ChannelName.Vibe2}
            // {ChannelID.Pitch, ChannelName.Vibe3},
            // {ChannelID.Pitch, ChannelName.Vibe4},
        };

    }
    public class Channel
    {
        public required string Name {get;set;}
        public required string FullName {get;set;}
        public Tuple<int, int>? RangePercentage {get;set;}
        public Tuple<int, int>? PositionPercentage {get;set;}
        public Tuple<int, int>? SpeedPercentage {get;set;}
        public string RangeName {get { return string.Format(ChannelDefault.RangeName, FullName); }}
        public string  PositionName {get { return string.Format(ChannelDefault.PositionName, FullName); }}
        public string  SpeedName {get { return string.Format(ChannelDefault.SpeedName, FullName); }}
        public string PhaseName {get { return string.Format(ChannelDefault.PhaseName, FullName); }}
        public Tuple<int, int>? PhasePercentage {get;set;} = Tuple.Create(0, 100);
        public string PhaseDescription
        {
            get
            {
                if(m_phaseDescription.Length == 0)
                    m_phaseDescription = string.Format(ChannelDefault.PhaseDescription, FullName);
                return m_phaseDescription;
            }
            set
            {
                m_phaseDescription = string.Format(value, FullName);
            }
        }
        public string RangeDescription 
        { 
            get
            {
                if(m_rangeDescription.Length == 0)
                    m_rangeDescription = string.Format(ChannelDefault.RangeDescription, FullName, RangePercentage?.Item1 ?? 0, RangePercentage?.Item2 ?? 100);
                return m_rangeDescription;
            }
            set 
            { 
                m_rangeDescription = string.Format(value, FullName, RangePercentage?.Item1 ?? 0, RangePercentage?.Item2 ?? 100);
            }
        }
        public string PositionDescription
        {
            get
            {
                if(m_positionDescription.Length == 0)
                    m_positionDescription = string.Format(ChannelDefault.PositionDescription, FullName, PositionPercentage?.Item1 ?? 0, PositionPercentage?.Item2 ?? 100);
                return m_positionDescription;
            }
            set 
            { 
                m_positionDescription = string.Format(value, FullName, PositionPercentage?.Item1 ?? 0, PositionPercentage?.Item2 ?? 100); 
            }
        }
        public string SpeedDescription
        {
            get
            {
                if(m_speedDescription.Length == 0)
                    m_speedDescription = string.Format(ChannelDefault.SpeedDescription, FullName, SpeedPercentage?.Item1 ?? 0, SpeedPercentage?.Item2 ?? 100);
                return m_speedDescription;
            }
            set 
            { 
                m_speedDescription = string.Format(value, FullName, SpeedPercentage?.Item1 ?? 0, SpeedPercentage?.Item2 ?? 100);}
            }
        public bool IsSwitch = false;
        public bool Enabled = true;
        public ChannelTarget Target = new();
        public float Speed = 0;
        public float Top = 5000;
        public float Bottom = 5000;
        public float Timer = 0;
        public float LastTimer = 0;
        public bool AtTop = false;
        /// <summary>
        /// Phase offset of this channel's oscillation relative to the stroke
        /// backbone, as a 0-1 fraction (0 = in sync, 0.5 = exactly opposite).
        /// Set from the AI/manual "phase" parameter; consumed by UpdateTCode.
        /// </summary>
        public float Phase = 0;
        public int Min = 0;
        public int Max = 9999;
        public string LastTCode = "";
        /// <summary>
        /// The last position percentage (0-100) successfully applied to this
        /// channel. Used as the oscillation center when a stroke call gives a
        /// range and speed but omits position, so the channel keeps moving around
        /// where it last was instead of being stopped. Null until first set.
        /// </summary>
        public int? LastPosition;
        /// <summary>
        /// The last range percentage (0-100) successfully applied to this
        /// channel. Used when a stroke call gives a speed but omits range, so
        /// the channel keeps oscillating with its previous range instead of
        /// being stopped. Null until first set.
        /// </summary>
        public int? LastRange;
        /// <summary>
        /// The last TCode command string this channel sent to the device. The
        /// update loop only sends a channel's command when this value changes,
        /// so each unique value crosses the (wireless) link exactly once.
        /// Null until first set (forces an initial send).
        /// </summary>
        public string? LastSentTCode = null;
        /// <summary>
        /// The phase-clock segment this channel last emitted ("up" = moving
        /// bottom->top, "down" = top->bottom). Used to fire exactly one toggle
        /// per half-cycle for phase-locked channels instead of streaming a new
        /// value every tick. Null until first set.
        /// </summary>
        public string? LastPhaseSegment = null;
        private string m_rangeDescription = "";
        private string m_positionDescription = "";
        private string m_speedDescription = "";
        private string m_phaseDescription = "";
        private readonly Mutex mutex = new();
        public bool Lock()
        {
            return false;//mutex.WaitOne();
        }
        public void Unlock()
        {
            //mutex.ReleaseMutex();
        }
    }
}