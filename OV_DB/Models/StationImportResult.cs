using System;

namespace OV_DB.Models
{
    /// <summary>How a region station import ended; sent with its last progress message.</summary>
    public class StationImportResult
    {
        public bool Success { get; set; }
        /// <summary>Stations OVDB did not have yet.</summary>
        public int Added { get; set; }
        /// <summary>Stations that were already there and got the current details.</summary>
        public int Existing { get; set; }
        /// <summary>How recent the OpenStreetMap data was, if the server said so.</summary>
        public DateTimeOffset? DataTimestamp { get; set; }
    }
}
