using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using GeoJSON.Net.Geometry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OV_DB.Enum;
using OV_DB.Helpers;
using OV_DB.Models;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;

namespace OV_DB.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class ImporterController : ControllerBase
    {
        private OVDBDatabaseContext _context;
        private readonly IRouteRegionsService _routeRegionsService;
        private readonly IOsmLineService _osmLineService;

        public ImporterController(OVDBDatabaseContext context, IRouteRegionsService routeRegionsService, IOsmLineService osmLineService)
        {
            _context = context;
            _routeRegionsService = routeRegionsService;
            _osmLineService = osmLineService;
        }

        [HttpGet("find")]
        public async Task<ActionResult> GetLinesAsync([FromQuery] string reference, [FromQuery] OSMRouteType? routeType, [FromQuery] string network, [FromQuery] DateTime? dateTime)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return BadRequest();
            }
            var responseList = await _osmLineService.FindLinesAsync(reference, routeType, network, dateTime);
            if (responseList == null)
            {
                return OsmUnreachable();
            }
            return Ok(responseList);
        }

        [HttpGet("network")]
        public async Task<ActionResult> GetNetworkLinesAsync([FromQuery] string network, [FromQuery] DateTime? dateTime)
        {
            if (string.IsNullOrWhiteSpace(network))
            {
                return BadRequest();
            }
            var responseList = await _osmLineService.FindNetworkLinesAsync(network, dateTime);
            if (responseList == null)
            {
                return OsmUnreachable();
            }
            return Ok(responseList);
        }

        [HttpGet("{id:int}/stops")]
        public async Task<ActionResult<List<OSMLineStop>>> GetStops(int id, [FromQuery] DateTime? dateTime)
        {
            var relation = await _osmLineService.GetRelationAsync(id, dateTime);
            return relation.Status switch
            {
                OsmLookupStatus.Unreachable => OsmUnreachable(),
                OsmLookupStatus.NotFound => NotFound(),
                _ => Ok(_osmLineService.ListStops(relation.Value))
            };
        }

        [HttpGet("{id:int}")]
        public async Task<ActionResult> Read(int id, [FromQuery] long from, [FromQuery] long to, [FromQuery] DateTime? dateTime)
        {
            var relation = await _osmLineService.GetRelationAsync(id, dateTime);
            return relation.Status switch
            {
                OsmLookupStatus.Unreachable => OsmUnreachable(),
                OsmLookupStatus.NotFound => NotFound(),
                _ => Ok(_osmLineService.ReadSection(relation.Value, from, to))
            };
        }

        // The Overpass service already tried every mirror, and the failure is not cached.
        private ObjectResult OsmUnreachable() =>
            StatusCode(502, "OpenStreetMap could not be reached, please try again later");

        [HttpPost("addRoute")]
        public async Task<ActionResult<Route>> ImportRouteToDatabaseAsync([FromBody] OSMLineDTO line)
        {
            var userIdClaim = User.GetUserId();
            if (userIdClaim < 0)
            {
                return Forbid();
            }

            var geojson = line.GeoJson;
            var coordinates =
                ((LineString)geojson.Features.Single().Geometry).Coordinates
                .Select(c => c.Longitude.ToString(CultureInfo.InvariantCulture) + ", " + c.Latitude.ToString(CultureInfo.InvariantCulture))
                .ToList();


            var lineString = new NetTopologySuite.Geometries.LineString(
                              ((LineString)geojson.Features.Single().Geometry).Coordinates.Select(c => new NetTopologySuite.Geometries.Coordinate(c.Longitude, c.Latitude)).ToArray()
                           );


            var route = new Route
            {
                LineString = lineString,
                Name = line.Name,
                Share = Guid.NewGuid(),
                RouteMaps = [],
                Regions = []
            };
            if (string.IsNullOrWhiteSpace(route.Name))
                route.Name = "Name";

            if (!string.IsNullOrWhiteSpace(line.Description))
            {
                route.Description = line.Description;
            }
            if (!string.IsNullOrWhiteSpace(line.Colour))
            {
                route.OverrideColour = line.Colour;
            }
            if (!string.IsNullOrWhiteSpace(line.Operator))
            {
                route.OperatingCompany = line.Operator;
            }
            if (!string.IsNullOrWhiteSpace(line.Ref))
            {
                route.LineNumber = line.Ref;
            }
            if (!string.IsNullOrWhiteSpace(line.From))
            {
                route.From = line.From;
            }
            if (!string.IsNullOrWhiteSpace(line.To))
            {
                route.To = line.To;
            }
            var maps = await _context.Maps.Where(m => m.UserId == userIdClaim).ToListAsync();

            var defaultMap = maps.Where(m => m.Default == true).FirstOrDefault();
            if (defaultMap == null)
            {
                defaultMap = maps.First();
            }

            route.RouteMaps.Add(new RouteMap { MapId = defaultMap.MapId });
            DistanceCalculationHelper.ComputeDistance(route);
            await _routeRegionsService.AssignRegionsToRouteAsync(route);

            _context.Routes.Add(route);
            await _context.SaveChangesAsync();
            return Ok(route);
        }
    }
}