using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PandaDocDotNetSDK
{

    /// <summary>Registers PandaDoc clients with Microsoft.Extensions.DependencyInjection.</summary>
    public static class PandaDocServiceCollectionExtensions
    {

        /// <summary>
        /// Registers one <see cref="PandaDocClient"/> singleton, exposed as <see cref="IPandaDocClient"/> and <see cref="IPandaDocDocumentFlow"/>.
        /// Reads <c>ApiKey</c> and <c>Environment</c> (Sandbox or Production, required) from the section and binds every other value
        /// onto <see cref="PandaDocClientOptions"/>. The key and options are validated now, so a bad configuration fails at startup.
        /// The container builds the client on first use, supplies its <see cref="Microsoft.Extensions.Logging.ILoggerFactory"/>, and disposes it.
        /// A second registration throws.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="pandaDoc">The <c>PandaDoc</c> configuration section.</param>
        public static IServiceCollection AddPandaDocClient(this IServiceCollection services, IConfiguration pandaDoc)
        {
            return services.AddPandaDocClient(pandaDoc, null);
        }

        /// <summary>
        /// Same as <see cref="AddPandaDocClient(IServiceCollection, IConfiguration)"/>, then runs <paramref name="configure"/> with the container,
        /// for callbacks such as <see cref="PandaDocClientOptions.OnCall"/> that need other services.
        /// </summary>
        public static IServiceCollection AddPandaDocClient(this IServiceCollection services, IConfiguration pandaDoc, Action<IServiceProvider, PandaDocClientOptions>? configure)
        {
            if (pandaDoc == null)
            {
                throw new ArgumentNullException(nameof(pandaDoc));
            }

            var environment = ReadEnvironment(pandaDoc);
            return services.AddPandaDocClient(pandaDoc["ApiKey"] ?? "", environment, options => pandaDoc.Bind(options), configure);
        }

        /// <summary>
        /// Registers one <see cref="PandaDocClient"/> singleton for <paramref name="environment"/>, exposed as <see cref="IPandaDocClient"/> and <see cref="IPandaDocDocumentFlow"/>.
        /// The key and options are validated now. The container builds the client on first use and disposes it.
        /// </summary>
        public static IServiceCollection AddPandaDocClient(this IServiceCollection services, string apiKey, PandaDocEnvironment environment, Action<PandaDocClientOptions>? configure = null)
        {
            return services.AddPandaDocClient(apiKey, environment, configure, null);
        }

        /// <summary>
        /// Registers one <see cref="PandaDocClient"/> singleton and runs <paramref name="configure"/> with the container when it is built.
        /// </summary>
        public static IServiceCollection AddPandaDocClient(this IServiceCollection services, string apiKey, PandaDocEnvironment environment, Action<IServiceProvider, PandaDocClientOptions> configure)
        {
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            return services.AddPandaDocClient(apiKey, environment, null, configure);
        }

        private static IServiceCollection AddPandaDocClient(this IServiceCollection services, string apiKey, PandaDocEnvironment environment, Action<PandaDocClientOptions>? configure, Action<IServiceProvider, PandaDocClientOptions>? withServices)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new ArgumentException("A PandaDoc API key is required. Set PandaDoc:ApiKey or pass it.", nameof(apiKey));
            }

            // Fail fast: the key, the environment, and the static configuration are checked at registration.
            PandaDocClient.BuildOptions(environment, configure);
            var key = apiKey.Trim();
            lock (services)
            {
                RejectDuplicate(services);
                services.Add(ServiceDescriptor.Singleton(provider =>
                {
                    var options = PandaDocClient.BuildOptions(environment, configure);
                    withServices?.Invoke(provider, options);
                    options.LoggerFactory ??= provider.GetService<ILoggerFactory>();
                    return new PandaDocClient(key, options);
                }));
                services.Add(ServiceDescriptor.Singleton<IPandaDocClient>(provider => provider.GetRequiredService<PandaDocClient>()));
                services.Add(ServiceDescriptor.Singleton<IPandaDocDocumentFlow>(provider => provider.GetRequiredService<PandaDocClient>()));
            }

            return services;
        }

        private static PandaDocEnvironment ReadEnvironment(IConfiguration pandaDoc)
        {
            var raw = pandaDoc["Environment"];
            if (string.IsNullOrWhiteSpace(raw)
                || !Enum.TryParse<PandaDocEnvironment>(raw.Trim(), ignoreCase: true, out var environment)
                || !Enum.IsDefined(environment)
                || int.TryParse(raw.Trim(), out _))
            {
                throw new InvalidOperationException("PandaDoc configuration needs Environment set to Sandbox or Production. It selects the published quota, so it must match the key.");
            }

            return environment;
        }

        /// <summary>
        /// Registers <see cref="PandaDocWorkspaces"/> and the token store.
        /// Organization calls use <see cref="PandaDocWorkspaces.Organization"/>. Document calls use <see cref="PandaDocWorkspaces.For(string)"/>.
        /// OAuth is configured only when <c>OAuth:ClientId</c>, <c>OAuth:ClientSecret</c>, and <c>OAuth:RedirectUri</c> are all present;
        /// some but not all of them throws <see cref="InvalidOperationException"/> naming the missing ones.
        /// Those three settings require a token store.
        /// </summary>
        public static IServiceCollection AddPandaDocWorkspaces(this IServiceCollection services, IConfiguration pandaDoc)
        {
            return services.AddPandaDocWorkspaces(pandaDoc, null);
        }

        /// <summary>
        /// Registers <see cref="PandaDocWorkspaces"/> (also as <see cref="IPandaDocWorkspaces"/>) with the given token store, sync or async.
        /// Pass a shared <paramref name="stateStore"/> when OAuth redirects can land on a different server than the one that started them.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="pandaDoc">The <c>PandaDoc</c> configuration section.</param>
        /// <param name="tokenStore">Durable grant storage. Required when OAuth is configured.</param>
        /// <param name="stateStore">Issued OAuth states. Defaults to an in-memory store for one server.</param>
        public static IServiceCollection AddPandaDocWorkspaces(this IServiceCollection services, IConfiguration pandaDoc, IPandaDocTokenStoreAsync? tokenStore, IPandaDocOAuthStateStoreAsync? stateStore = null)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            if (pandaDoc == null)
            {
                throw new ArgumentNullException(nameof(pandaDoc));
            }

            var environment = ReadEnvironment(pandaDoc);
            var clientId = pandaDoc["OAuth:ClientId"];
            var clientSecret = pandaDoc["OAuth:ClientSecret"];
            var redirect = pandaDoc["OAuth:RedirectUri"];
            var oauthConfigured = !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret) && !string.IsNullOrWhiteSpace(redirect);
            if (!oauthConfigured && (!string.IsNullOrWhiteSpace(clientId) || !string.IsNullOrWhiteSpace(clientSecret) || !string.IsNullOrWhiteSpace(redirect)))
            {
                // A partial OAuth section would otherwise register an API-key-only registry without saying so. Names only, never values.
                var missing = new List<string>(3);
                if (string.IsNullOrWhiteSpace(clientId))
                {
                    missing.Add("OAuth:ClientId");
                }

                if (string.IsNullOrWhiteSpace(clientSecret))
                {
                    missing.Add("OAuth:ClientSecret");
                }

                if (string.IsNullOrWhiteSpace(redirect))
                {
                    missing.Add("OAuth:RedirectUri");
                }

                throw new InvalidOperationException("PandaDoc OAuth is partly configured. Set all of OAuth:ClientId, OAuth:ClientSecret, and OAuth:RedirectUri, or none. Missing: "
                    + string.Join(", ", missing) + ".");
            }

            if (oauthConfigured && tokenStore == null)
            {
                throw new InvalidOperationException("PandaDoc OAuth requires a token store.");
            }

            IPandaDocTokenStoreAsync store = tokenStore ?? new PandaDocMemoryTokenStore();

            PandaDocWorkspaces Build(ILoggerFactory? loggerFactory)
            {
                void Configure(PandaDocClientOptions options)
                {
                    pandaDoc.Bind(options);
                    options.LoggerFactory ??= loggerFactory;
                }

                var client = environment == PandaDocEnvironment.Sandbox
                    ? PandaDocClient.ForSandbox(pandaDoc["ApiKey"] ?? "", Configure)
                    : PandaDocClient.ForProduction(pandaDoc["ApiKey"] ?? "", Configure);
                PandaDocOAuth? oauth = null;
                try
                {
                    PandaDocOAuthApp? app = null;
                    if (oauthConfigured)
                    {
                        app = new PandaDocOAuthApp(clientId!, clientSecret!, redirect!);
                        oauth = new PandaDocOAuth(client.Options);
                    }

                    return new PandaDocWorkspaces(client, client.Options, null, oauth, app, store, ownsOrganization: true, stateStore: stateStore);
                }
                catch
                {
                    oauth?.Dispose();
                    client.Dispose();
                    throw;
                }
            }

            // Fail fast without building a client: a client would configure the process-wide per-key state, which outlives it.
            if (string.IsNullOrWhiteSpace(pandaDoc["ApiKey"]))
            {
                throw new ArgumentException("A PandaDoc API key is required. Set PandaDoc:ApiKey.", nameof(pandaDoc));
            }

            PandaDocClient.BuildOptions(environment, options => pandaDoc.Bind(options));
            if (oauthConfigured)
            {
                _ = new PandaDocOAuthApp(clientId!, clientSecret!, redirect!);
            }

            var added = new List<ServiceDescriptor>
            {
                ServiceDescriptor.Singleton(provider => Build(provider.GetService<ILoggerFactory>())),
                ServiceDescriptor.Singleton<IPandaDocWorkspaces>(provider => provider.GetRequiredService<PandaDocWorkspaces>())
            };
            var tokens = new List<ServiceDescriptor> { ServiceDescriptor.Singleton(store) };
            if (store is IPandaDocTokenStore syncStore)
            {
                tokens.Add(ServiceDescriptor.Singleton(syncStore));
            }
            lock (services)
            {
                RejectDuplicate(services);
                RejectStoreConflict(services, store);

                foreach (var token in tokens)
                {
                    if (!HasService(services, token.ServiceType))
                    {
                        added.Add(token);
                    }
                }

                try
                {
                    foreach (var descriptor in added)
                    {
                        services.Add(descriptor);
                    }
                }
                catch
                {
                    foreach (var descriptor in added)
                    {
                        services.Remove(descriptor);
                    }

                    throw;
                }
            }

            return services;
        }

        private static void RejectStoreConflict(IServiceCollection services, IPandaDocTokenStoreAsync store)
        {
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType != typeof(IPandaDocTokenStore) && descriptor.ServiceType != typeof(IPandaDocTokenStoreAsync))
                {
                    continue;
                }

                if (ReferenceEquals(descriptor.ImplementationInstance, store))
                {
                    return;
                }

                throw new InvalidOperationException("PandaDoc token store is already registered. Pass that store to AddPandaDocWorkspaces.");
            }
        }

        private static bool HasService(IServiceCollection services, Type serviceType)
        {
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType == serviceType)
                {
                    return true;
                }
            }

            return false;
        }

        private static void RejectDuplicate(IServiceCollection services)
        {
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType == typeof(PandaDocClient) || descriptor.ServiceType == typeof(IPandaDocClient) || descriptor.ServiceType == typeof(IPandaDocDocumentFlow) || descriptor.ServiceType == typeof(PandaDocWorkspaces) || descriptor.ServiceType == typeof(IPandaDocWorkspaces))
                {
                    throw new InvalidOperationException("PandaDocClient is already registered.");
                }
            }
        }

    }

}
