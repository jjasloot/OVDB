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
using OV_DB.Services.Network;
using OVDB_database.Database;
using OVDB_database.Models;

namespace OV_DB.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class ImporterController : ControllerBase
    {
        private readonly IOsmLineService _osmLineService;

        public ImporterController(IOsmLineService osmLineService)
        {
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
        public async Task<ActionResult<Route>> ImportRouteToDatabaseAsync([FromBody] OSMLineDTO line, [FromServices] IRouteImportService routeImportService)
        {
            var userIdClaim = User.GetUserId();
            if (userIdClaim < 0)
            {
                return Forbid();
            }
            // On the user's default map and without a type, as always: the route editor that
            // opens next is where the rest is filled in.
            var route = await routeImportService.ImportAsync(userIdClaim, line);
            NetworkMatchQueueService.Queue.Enqueue(new RouteChanged(route.RouteId));
            return Ok(route);
        }
    }
}