using Microsoft.EntityFrameworkCore;

namespace OVDB_database.Models
{
    /// <summary>
    /// How much of a route lies in one of its regions, as a share of its length (0–1). Measured when
    /// the route's regions are assigned, so km per country or province is the part inside it rather
    /// than the whole trip in every country it touches. Times the route's km gives the km inside, so
    /// a corrected length (OverrideDistance) carries through.
    /// </summary>
    [PrimaryKey(nameof(RouteId), nameof(RegionId))]
    public class RouteRegionShare
    {
        public int RouteId { get; set; }
        public Route Route { get; set; }
        public int RegionId { get; set; }
        public double Fraction { get; set; }
    }
}
