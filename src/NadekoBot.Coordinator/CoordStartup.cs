using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NadekoBot.Coordinator.Api;

namespace NadekoBot.Coordinator
{
    public class CoordStartup
    {
        public IConfiguration Configuration { get; }
        
        public CoordStartup(IConfiguration config)
        {
            EnsureLoopbackBind(config);
            Configuration = config;
        }

        // The coordinator routes (restart, stop, reload, config text) have no
        // authentication, so anyone who can reach the port can stop the bot
        // and rewrite config. Refuse a non-loopback bind at startup instead
        // of only serving it: the default config binds loopback, and a
        // wildcard/host bind is an operator mistake or a deliberate exposure
        // that needs an authenticated proxy in front instead. The key-gated
        // dashboard API port is listened on programmatically in Program.cs,
        // not via these config keys, so it is not affected.
        internal static void EnsureLoopbackBind(IConfiguration config)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddConfiguredUrls(config, candidates);
            AddUrls(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"), candidates);

            var violations = new List<string>();
            foreach (var address in candidates)
            {
                if (IsUnixSocketAddress(address))
                    continue;

                // Kestrel accepts wildcard binds (http://*:3442, http://+:3442)
                // that Uri rejects; anything unparseable fails closed rather
                // than being skipped, as a skipped typo could still bind.
                if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
                {
                    violations.Add(address);
                    continue;
                }

                if (uri.Scheme is "unix" or "npipe")
                    continue;

                var loopback = string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                               || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
                if (!loopback)
                    violations.Add(address);
            }

            if (violations.Count > 0)
                throw new InvalidOperationException(
                    $"Refusing to listen on non-loopback address(es) {string.Join(", ", violations)}: "
                    + "the coordinator routes have no authentication, so anyone who can reach the port can "
                    + "restart or stop shards and rewrite config. Bind loopback (e.g. http://localhost:3442); "
                    + "put an authenticated proxy in front if remote access is needed.");
        }

        private static void AddConfiguredUrls(IConfiguration config, HashSet<string> candidates)
        {
            AddUrls(config["urls"], candidates);

            foreach (var endpoint in config.GetSection("Kestrel:Endpoints").GetChildren())
                AddUrls(endpoint["Url"], candidates);
        }

        private static void AddUrls(string urls, HashSet<string> candidates)
        {
            if (string.IsNullOrWhiteSpace(urls))
                return;

            foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                candidates.Add(url);
        }

        private static bool IsUnixSocketAddress(string address)
            => address.StartsWith("http://unix:", StringComparison.OrdinalIgnoreCase)
               || address.StartsWith("https://unix:", StringComparison.OrdinalIgnoreCase);

        public void ConfigureServices(IServiceCollection services)
        {
            services.ConfigureHttpJsonOptions(static o =>
                o.SerializerOptions.TypeInfoResolverChain.Insert(0, CoordJsonContext.Default));
            services.AddSingleton<CoordinatorRunner>();
            services.AddSingleton<IHostedService, CoordinatorRunner>(
                serviceProvider => serviceProvider.GetRequiredService<CoordinatorRunner>());
            services.AddSingleton<VoteRelay>();
            services.AddCoordApi();
        }
        
        public void Configure(
            IApplicationBuilder app,
            IWebHostEnvironment env,
            CoordApiEndpoint api,
            IHostApplicationLifetime lifetime,
            IServer server)
        {
            lifetime.ApplicationStarted.Register(() => ShardProtocol.WarnIfNotLoopback(server.Features.Get<IServerAddressesFeature>(), api));

            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseCoordApiGate(api);

            app.UseRouting();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapShardProtocol();

                if (api.Enabled)
                    endpoints.MapCoordApi();
            });
        }
    }
}
