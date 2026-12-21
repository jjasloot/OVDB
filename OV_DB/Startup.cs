using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SpaServices.AngularCli;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using Microsoft.AspNetCore.OData;
using Microsoft.OpenApi.Models;
using Newtonsoft.Json;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using OV_DB.Services;
using OV_DB.Hubs;
using OV_DB.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Telegram.Bot.AspNetCore;

namespace OV_DB
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // Secrets come from the environment (or the gitignored appsettings.Development.json), never
        // from the public appsettings.json; a missing one stops startup instead of running without it.
        private string Required(string key) => Configuration[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Configuration value {key} is not set");

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            services.Configure<IISServerOptions>(options =>
            {
                options.AllowSynchronousIO = true;
            });
            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "Toegangspassen_backend", Version = "v1" });
                c.AddSecurityDefinition("Bearer",
                    new OpenApiSecurityScheme
                    {
                        Description = "JWT Authorization header using the Bearer scheme.",
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer"
                    }
                );
                c.AddSecurityRequirement(new OpenApiSecurityRequirement{
                    {
                        new OpenApiSecurityScheme{
                            Reference = new OpenApiReference{
                                Id = "Bearer",
                                Type = ReferenceType.SecurityScheme
                            }
                        },new List<string>()
                    }
                });
            });
            services.AddDbContext<OVDBDatabaseContext>(options =>
            {
                var connectionString = Required("DBCONNECTIONSTRING");
                options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString),
                    options => options
                    .UseNetTopologySuite()
                    .EnableRetryOnFailure()
                    );
#if DEBUG
                //Log all sql commands
                //options.LogTo(Console.WriteLine, Microsoft.Extensions.Logging.LogLevel.Information);
                options.EnableSensitiveDataLogging();
#endif

            });
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "bearer";
                options.DefaultChallengeScheme = "bearer";
            }).AddJwtBearer("bearer", options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateAudience = true,
                    ValidAudience = "OVDB",
                    ValidateIssuer = true,
                    ValidIssuer = Configuration["Tokens:Issuer"],
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Required("JWTSigningKey"))),
                    ValidateLifetime = true
                };
                options.Events = new JwtBearerEvents
                {
                    OnAuthenticationFailed = context =>
                    {
                        if (context.Exception.GetType() == typeof(SecurityTokenExpiredException))
                        {
                            context.Response.Headers.Append("Token-Expired", "true");
                        }
                        return Task.CompletedTask;
                    },
                    // WebSockets cannot send an Authorization header; SignalR passes the JWT
                    // as an access_token query parameter on the handshake instead
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        var path = context.HttpContext.Request.Path;
                        if (!string.IsNullOrEmpty(accessToken)
                            && (path.StartsWithSegments("/traewellingHub")
                                || path.StartsWithSegments("/mapGenerationHub")
                                || path.StartsWithSegments("/stationsHub")))
                        {
                            context.Token = accessToken;
                        }
                        return Task.CompletedTask;
                    }
                };
            });
            services.AddControllers()
                .AddOData(r => r.Select().Filter().AddRouteComponents("odata", GetEdmModel()))
                .AddJsonOptions(options =>
                {
                    options.JsonSerializerOptions.Converters.Add(new NetTopologySuite.IO.Converters.GeoJsonConverterFactory());
                });

            // Add response caching
            services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true; // Required — default is false, so HTTPS responses are not compressed
                // Route exports are tens of MB of coordinates and compress ~10x.
                options.MimeTypes = [.. Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes, "application/geo+json"];
                options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
                options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
            });
            services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(options =>
                options.Level = System.IO.Compression.CompressionLevel.Fastest);
            services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(options =>
                options.Level = System.IO.Compression.CompressionLevel.Optimal);

            services.AddSpaStaticFiles(configuration =>
            {
                configuration.RootPath = "OVDBFrontend/dist/OVDBFrontend/browser";
            });
            services.AddCors(c =>
            {
                c.AddDefaultPolicy(p =>
                {
                    p.WithOrigins("http://localhost:4200", "https://ovdb.infinityx.nl");
                    p.AllowAnyHeader();
                    p.AllowAnyMethod();
                    p.AllowCredentials();
                });
            });
            services.AddMvc(options =>
            {
                options.EnableEndpointRouting = false;
            }).AddNewtonsoftJson(ops => ops.SerializerSettings.ReferenceLoopHandling = ReferenceLoopHandling.Ignore);
            services.ConfigureTelegramBotMvc();
            services.AddSignalR();
            services.AddTransient<IRouteRegionsService, RouteRegionsService>();
            services.AddTransient<IStationRegionsService, StationRegionsService>();
            services.AddTransient<ITimezoneService, TimezoneService>();
            services.AddSingleton<IFontLoader, FontLoader>();
            services.AddHttpClient("Telegram");
            services.AddScoped<TelegramBotService>();
            services.AddScoped<ITrainlogExportService, TrainlogExportService>();
            services.AddScoped<IAchievementService, AchievementService>();
            services.AddScoped<IStationVisitService, StationVisitService>();
            services.AddScoped<IRouteInstanceService, RouteInstanceService>();
            services.AddScoped<IRouteImportService, RouteImportService>();
            services.AddScoped<IStationTripMatcher, StationTripMatcher>();
            services.AddScoped<IStationSuggestionService, StationSuggestionService>();
            // Singleton so the ~65 MB route/station index is built once and shared, then dropped
            // again once nobody has asked for a match in a while.
            services.AddSingleton<IMatcherIndexCache, MatcherIndexCache>();
            services.AddSingleton<IFeatureService, FeatureService>();
            services.AddHttpClient(TraewellingApiClient.HTTP_CLIENT_NAME,client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "OVDB/1.0 (https://github.com/jjasloot/OVDB; contact-me jaapslootbeek@gmail.com)");
            });
            services.AddScoped<ITraewellingApiClient, TraewellingApiClient>();
            services.AddScoped<TraewellingTripMapper>();
            services.AddScoped<ITrawellingService, TrawellingService>();
            // Singleton so the Träwelling rate-limit budget is shared across request scopes.
            services.AddSingleton<ITraewellingRateLimiter, TraewellingRateLimiter>();
            // Both of these act on live Träwelling tokens shortly after boot, and refresh tokens
            // rotate on use — so a second instance running against a copy of the database (a
            // restored dump on a dev machine, say) would silently invalidate the real one. Off by
            // configuration rather than by remembering not to start the app.
            if (Configuration.GetValue("Traewelling:EnableBackgroundServices", true))
            {
                services.AddHostedService<TraewellingTokenRefreshService>();
                services.AddHostedService<TraewellingInboxSweepService>();
            }

            // Not behind that flag: this one only acts on a user pressing the button, and
            // then it has to run wherever they pressed it.
            services.AddSingleton<ITraewellingResyncQueue, TraewellingResyncQueue>();
            services.AddHostedService<TraewellingResyncService>();

            // Same arrangement for the route index: opening the backfill page queues the build
            // rather than stalling the first station request on it.
            services.AddSingleton<IMatcherWarmupQueue, MatcherWarmupQueue>();
            services.AddHostedService<MatcherWarmupService>();

            // Register named HttpClients for different services to avoid socket exhaustion
            services.AddHttpClient("OSM", client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "OVDB/1.0 (contact-me jaapslootbeek@gmail.com)");
                client.Timeout = TimeSpan.FromSeconds(240);
            }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                // Overpass responses are large JSON bodies that compress ~10x.
                AutomaticDecompression = System.Net.DecompressionMethods.All
            });
            // Network assembly asks Overpass for up to 900 s ([timeout:900]); the 240 s above would
            // abandon those answers. OverpassService picks this client from the query's own timeout.
            services.AddHttpClient(OverpassService.LongQueryClientName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "OVDB/1.0 (contact-me jaapslootbeek@gmail.com)");
                client.Timeout = TimeSpan.FromSeconds(1020);
            }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All
            });
            // Singleton so the per-endpoint failure cooldowns are shared across requests.
            services.AddSingleton<IOverpassService, OverpassService>();
            // Bounded cache for parsed OSM relation data; entries are sized by element
            // count so a handful of huge routes can't grow memory without limit.
            services.AddKeyedSingleton<Microsoft.Extensions.Caching.Memory.IMemoryCache>("OsmCache",
                (_, _) => new Microsoft.Extensions.Caching.Memory.MemoryCache(
                    new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions { SizeLimit = 100_000 }));
            // Finding and reading lines in OpenStreetMap, for the web importer and the MCP tools.
            // Singleton: it holds the per-user lookup budget of its limited callers.
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<IOsmLineService, OsmLineService>();

            // Throttle unauthenticated, guessable endpoints (login, refresh, register,
            // sharing-link name lookup) per client IP to blunt brute force / enumeration.
            services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddPolicy("auth", httpContext =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 10,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
            });

            // Production sits behind the Synology reverse proxy, which reaches the container over
            // Docker's network, so every request arrived from the proxy's address and all users
            // shared one rate-limit budget (token refresh included). Take the client IP from
            // X-Forwarded-For, but only when the hop is loopback or Docker's private range:
            // trusting the header from anywhere would let a client pick its own IP and skip the
            // limit.
            services.Configure<ForwardedHeadersOptions>(options => ConfigureForwardedHeaders(
                options, Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>()));

            services.AddOvdbMcp(Configuration);

            services.AddHostedService<UpdateRegionService>();
            services.AddHostedService<RefreshRoutesService>();
            // Catches up the routes whose share per region was never measured; stops when done.
            services.AddHostedService<RouteRegionSharesBackfillService>();
            services.AddHostedService<OV_DB.Services.Network.RegionNetworkAssemblyService>();
            services.AddHostedService<OV_DB.Services.Network.NetworkMatchQueueService>();
            services.AddScoped<OV_DB.Services.Network.INetworkMatchService, OV_DB.Services.Network.NetworkMatchService>();
            services.AddSingleton<OV_DB.Services.Network.INetworkMatchIndexCache, OV_DB.Services.Network.NetworkMatchIndexCache>();

            NetTopologySuite.NtsGeometryServices.Instance = new NetTopologySuite.NtsGeometryServices(
   NetTopologySuite.Geometries.GeometryOverlay.NG);
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            // First, so everything after it (the rate limiter in particular) sees the real client IP.
            app.UseForwardedHeaders();
            // Add response compression early in the pipeline
            app.UseResponseCompression();

            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
                app.UseSwagger();
                app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "OVDB"));
            }
            else
            {
                //app.UseExceptionHandler("/Error");
                //The default HSTS value is 30 days.You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHttpsRedirection();
                app.UseHsts();
            }
            app.UseStaticFiles();
            if (!env.IsDevelopment())
            {
                app.UseSpaStaticFiles();
            }

            app.UseRouting();
            app.UseRateLimiter();
            app.UseCors();
            app.UseXfo(o => o.SameOrigin());
            app.UseXContentTypeOptions();
            app.UseXXssProtection(options => options.EnabledWithBlockMode());
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(r =>
            {
                r.MapHub<MapGenerationHub>("/mapGenerationHub");
                r.MapHub<TraewellingHub>("/traewellingHub");
                r.MapHub<StationsHub>("/stationsHub");
                r.MapControllers();
                r.MapOvdbMcp(Configuration);
                if (env.IsDevelopment())
                {
                    r.MapSwagger();
                }
            });
            // No try/catch: a failed migration must stop startup. Swallowing it served new code
            // against the old schema, which fails confusingly or, worse, half-succeeds.
            using (var serviceScope = app.ApplicationServices.GetRequiredService<IServiceScopeFactory>().CreateScope())
            {
                serviceScope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>().Database.Migrate();
            }
            app.UseSpa(spa =>
            {
                // To learn more about options for serving an Angular SPA from ASP.NET Core,
                // see https://go.microsoft.com/fwlink/?linkid=864501

                spa.Options.SourcePath = "OVDBFrontend";

                // Don't add spa.UseAngularCliServer here: it waits for the dev server to
                // print "open your browser on <url>", which is the old webpack message.
                // Angular's esbuild dev server prints "Local: <url>" instead, so it always
                // times out. Development launches `ng serve` via Microsoft.AspNetCore.SpaProxy
                // (see SpaProxyServerUrl/SpaProxyLaunchCommand in OV_DB.csproj) instead.
            });
        }

        /// <param name="knownProxies">
        /// Extra proxy addresses to trust (config ForwardedHeaders:KnownProxies), for when the
        /// container sees the proxy as a LAN address, e.g. host networking or no Docker userland proxy.
        /// </param>
        internal static void ConfigureForwardedHeaders(ForwardedHeadersOptions options, string[] knownProxies = null)
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.16.0.0/12"));
            foreach (var proxy in knownProxies ?? [])
            {
                options.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
            }
        }

        public static IEdmModel GetEdmModel()
        {
            var builder = new ODataConventionModelBuilder();
            builder.EntitySet<RouteInstance>("RouteInstances");
            builder.EntitySet<Route>("Routes");
            builder.EntitySet<Region>("Regions");
            builder.EntitySet<RouteType>("Types");
            // Keep account data (password hash, tokens, webhook secrets) out of the queryable
            // model, so no $filter path can reach it. The convention builder pulls in every type
            // reachable through navigation properties, so each path to User is cut here;
            // ODataFilterTests fails if a new one appears.
            builder.EntityType<Map>().Ignore(m => m.User);
            builder.EntityType<StationVisit>().Ignore(v => v.User);
            builder.EntityType<StationGrouping>().Ignore(g => g.User);
            builder.EntityType<StationMap>().Ignore(m => m.User);
            builder.EntityType<StationSuggestionDismissal>().Ignore(d => d.User);
            return builder.GetEdmModel();
        }
    }
}
