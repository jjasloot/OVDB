using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace OVDB_database.Database
{
    public class OVDBDatabaseContext : DbContext
    {

        public OVDBDatabaseContext() : base()
        {
        }
        public OVDBDatabaseContext(DbContextOptions<OVDBDatabaseContext> dbOptions) : base(dbOptions)
        {
        }
        public DbSet<Route> Routes { get; set; }
        public DbSet<Map> Maps { get; set; }
        public DbSet<RouteMap> RoutesMaps { get; set; }
        public DbSet<RouteType> RouteTypes { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<RouteInstance> RouteInstances { get; set; }
        public DbSet<RouteInstanceProperty> RouteInstanceProperties { get; set; }
        public DbSet<Station> Stations { get; set; }
        public DbSet<StationVisit> StationVisits { get; set; }
        public DbSet<StationSuggestionDismissal> StationSuggestionDismissals { get; set; }
        public DbSet<StationMap> StationMaps { get; set; }
        public DbSet<Region> Regions { get; set; }
        public DbSet<Request> Requests { get; set; }
        public DbSet<StationGrouping> StationGroupings { get; set; }
        public DbSet<Operator> Operators { get; set; }
        public DbSet<TrawellingIgnoredStatus> TrawellingIgnoredStatuses { get; set; }
        public DbSet<TrawellingInboxStatus> TrawellingInboxStatuses { get; set; }
        public DbSet<RefreshToken> RefreshTokens { get; set; }
        public DbSet<StationMergeIgnore> StationMergeIgnores { get; set; }
        public DbSet<McpToken> McpTokens { get; set; }
        public DbSet<McpChange> McpChanges { get; set; }
        public DbSet<RouteRegionShare> RouteRegionShares { get; set; }
        public DbSet<RegionNetwork> RegionNetworks { get; set; }
        public DbSet<NetworkEdge> NetworkEdges { get; set; }
        public DbSet<NetworkEdgeRegion> NetworkEdgeRegions { get; set; }
        public DbSet<RouteNetworkEdge> RouteNetworkEdges { get; set; }
        public DbSet<NetworkWayOverride> NetworkWayOverrides { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (!options.IsConfigured)
            {
                throw new Exception("Not Configured");
            }
        }


        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Station>().Property(s => s.Hidden).HasDefaultValue(false);
            modelBuilder.Entity<Station>().Property(s => s.Special).HasDefaultValue(false);

            modelBuilder.Entity<StationVisit>(entity =>
            {
                // Deleting a trip must not delete visits: the date survives, the evidence link does
                // not. Two separate links because the two levels can come from different trips.
                entity.HasOne(sv => sv.FirstStoppedRouteInstance)
                    .WithMany()
                    .HasForeignKey(sv => sv.FirstStoppedRouteInstanceId)
                    .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(sv => sv.FirstEntryExitRouteInstance)
                    .WithMany()
                    .HasForeignKey(sv => sv.FirstEntryExitRouteInstanceId)
                    .OnDelete(DeleteBehavior.SetNull);
            });
            // One level below the country suits almost every country, so existing rows and new
            // regions both default to it rather than to 0, which would collect nothing.
            modelBuilder.Entity<Region>().Property(r => r.AchievementRegionDepth).HasDefaultValue(1);

            // Network completion: cascades do all the invalidation. Reassembling a network deletes
            // its edges and thereby their match rows; deleting a route deletes its match rows.
            modelBuilder.Entity<NetworkEdge>()
                .HasOne(e => e.Network).WithMany(n => n.Edges)
                .HasForeignKey(e => e.RegionNetworkId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<RouteNetworkEdge>()
                .HasOne(m => m.Edge).WithMany(e => e.Matches)
                .HasForeignKey(m => m.NetworkEdgeId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<RouteNetworkEdge>()
                .HasOne(m => m.Route).WithMany()
                .HasForeignKey(m => m.RouteId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<NetworkWayOverride>()
                .HasOne(o => o.Region).WithMany()
                .HasForeignKey(o => o.RegionId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<RegionNetwork>()
                .HasOne(n => n.Region).WithMany()
                .HasForeignKey(n => n.RegionId).OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<Operator>(entity =>
             {
                 entity.HasKey(e => e.Id);
                 entity.Property(e => e.Names)
                     .HasConversion(
                         v => string.Join(',', v),
                         v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList())
                     .Metadata.SetValueComparer(
                         new ValueComparer<List<string>>(
                             (c1, c2) => c1.SequenceEqual(c2),
                             c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                             c => c.ToList()));
             });

            modelBuilder.Entity<Operator>().HasMany(o => o.RunsTrainsInRegions).WithMany(r => r.OperatorsRunningTrains);
            modelBuilder.Entity<Operator>().HasMany(o => o.RestrictToRegions).WithMany(r => r.OperatorsRestrictedToRegion);

            // A route's share in each of its regions goes with the route, and with the region.
            modelBuilder.Entity<RouteRegionShare>(entity =>
            {
                entity.HasOne(s => s.Route).WithMany().HasForeignKey(s => s.RouteId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<Region>().WithMany().HasForeignKey(s => s.RegionId).OnDelete(DeleteBehavior.Cascade);
            });

            // RefreshToken configuration
            modelBuilder.Entity<RefreshToken>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.Token).IsUnique();
                entity.HasIndex(e => e.UserId);
                entity.HasIndex(e => e.ExpiresAt);
                entity.HasIndex(e => e.IsRevoked);
                entity.Property(e => e.Token).IsRequired().HasMaxLength(256);
                entity.Property(e => e.DeviceInfo).HasMaxLength(500);
                entity.HasOne(e => e.User)
                    .WithMany(u => u.RefreshTokens)
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<McpToken>(entity =>
            {
                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<McpChange>(entity =>
            {
                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
                // The log outlives the token that wrote it.
                entity.HasOne(e => e.Token)
                    .WithMany()
                    .HasForeignKey(e => e.TokenId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // User entity configuration
            modelBuilder.Entity<User>(entity =>
            {
                entity.HasIndex(e => e.Email).IsUnique();
                entity.HasIndex(e => e.Guid).IsUnique();
                entity.HasIndex(e => e.TelegramUserId).IsUnique()
                    .HasFilter("[TelegramUserId] IS NOT NULL");
            });

            // StationMap entity configuration
            modelBuilder.Entity<StationMap>(entity =>
            {
                entity.HasIndex(e => e.MapGuid).IsUnique();
            });

            // StationGrouping entity configuration
            modelBuilder.Entity<StationGrouping>(entity =>
            {
                entity.HasIndex(e => e.MapGuid).IsUnique();
            });

            // RouteInstanceProperty entity configuration
            modelBuilder.Entity<RouteInstanceProperty>(entity =>
            {
                entity.HasIndex(e => new { e.RouteInstanceId, e.Key });
            });
            // StationMergeIgnore entity configuration
            modelBuilder.Entity<StationMergeIgnore>(entity =>
            {
                entity.HasIndex(e => new { e.Station1Id, e.Station2Id }).IsUnique();
                entity.HasOne(e => e.Station1)
                    .WithMany()
                    .HasForeignKey(e => e.Station1Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(e => e.Station2)
                    .WithMany()
                    .HasForeignKey(e => e.Station2Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });
        }


    }
}
