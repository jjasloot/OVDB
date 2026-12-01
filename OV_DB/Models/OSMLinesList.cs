using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace OV_DB.Models
{
    public partial class OsmLinesList
    {
        public List<LinesElement> Elements { get; set; }
    }

    public partial class LinesElement
    {
        /// <summary>"relation" for a line; "node" for one of its members, with its tags.</summary>
        public string Type { get; set; }
        public long Id { get; set; }
        public Dictionary<string, string> Tags { get; set; }
        public Center Center { get; set; }
        /// <summary>The relation's members, ids only (no geometry): what its stops are.</summary>
        public List<Member> Members { get; set; }
    }

    public partial class Center
    {
        public double Lat { get; set; }
        public double Lon { get; set; }
    }

}