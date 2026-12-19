#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Tools
{
    /// <summary>A package as list_packages and search_packages describe it. Names and texts come from the project or the registry: they are data.</summary>
    public sealed class PackageDescription
    {
        public string Name { get; set; } = "";

        public string? DisplayName { get; set; }

        /// <summary>The installed version; for a package from a git URL or a local path what Unity makes of it.</summary>
        public string? Version { get; set; }

        /// <summary>In a search: the newest version that fits this Unity.</summary>
        public string? LatestVersion { get; set; }

        /// <summary>Registry, BuiltIn, Embedded, Local, LocalTarball or Git.</summary>
        public string Source { get; set; } = "";

        /// <summary>True: the project lists it itself. False: it is here because another package needs it.</summary>
        public bool? Direct { get; set; }

        /// <summary>In a search: the project has this package.</summary>
        public bool? Installed { get; set; }

        /// <summary>The git URL or the local path; null for the others.</summary>
        public string? Location { get; set; }

        public string? Description { get; set; }

        /// <summary>What Unity reports as wrong with the package.</summary>
        public List<string>? Problems { get; set; }

        /// <summary>The packages that it needs, as name@version; known only for a package that was asked for by its name.</summary>
        [JsonIgnore]
        internal List<string>? Needs { get; set; }
    }

    /// <summary>The Package Manager has failed, such as without a network. The message is the one of Unity.</summary>
    internal sealed class PackageRequestException : Exception
    {
        public PackageRequestException(string message)
            : base(message)
        {
        }
    }

    /// <summary>A change of packages that Unity carries out.</summary>
    internal interface IPackageRequest
    {
        bool IsDone { get; }

        /// <summary>Why Unity has refused or failed; null while it goes on and when it has succeeded.</summary>
        string? Error { get; }
    }

    /// <summary>The Package Manager of Unity; tests play it, because the real one needs a network and changes the project.</summary>
    internal interface IPackageClient
    {
        /// <exception cref="PackageRequestException">The Package Manager has failed.</exception>
        Task<IReadOnlyList<PackageDescription>> ListAsync(bool includeIndirect, CancellationToken cancellationToken);

        /// <param name="offline">Only what the Package Manager has in its cache.</param>
        /// <exception cref="PackageRequestException">The registry cannot be reached, or the cache is empty.</exception>
        Task<IReadOnlyList<PackageDescription>> SearchAllAsync(bool offline, CancellationToken cancellationToken);

        /// <summary>Asks for one package by its name, or by name@version. The list of the registry does not have every package.</summary>
        /// <returns>Null when there is none.</returns>
        /// <exception cref="PackageRequestException">The registry cannot be reached.</exception>
        Task<PackageDescription?> FindAsync(string id, CancellationToken cancellationToken);

        IPackageRequest AddAndRemove(IReadOnlyList<string> add, IReadOnlyList<string> remove);

        /// <summary>Makes Unity read the files of the packages again.</summary>
        void Resolve();
    }

    internal static class PackageClients
    {
        internal static IPackageClient Current { get; set; } = new UnityPackageClient();
    }

    /// <summary>The requests that a change of packages has started in this domain. A reload of the scripts loses them.</summary>
    internal static class PackageChanges
    {
        private static readonly Dictionary<string, IPackageRequest> Open = new Dictionary<string, IPackageRequest>(StringComparer.Ordinal);

        private static readonly Dictionary<string, Task> Answers = new Dictionary<string, Task>(StringComparer.Ordinal);

        /// <summary>
        /// The Package Manager does one thing after the other. When the request itself is lost, its answer to a new question says that it has
        /// done everything that came before, such as a slow download.
        /// </summary>
        /// <returns>True when it has answered, in whatever way.</returns>
        public static bool HasCaughtUp(string requestId)
        {
            if (!Answers.TryGetValue(requestId, out var answer))
            {
                Answers[requestId] = answer = PackageClients.Current.ListAsync(false, CancellationToken.None);
            }

            // Looked at, so that a failure is not reported as one that nobody has seen.
            _ = answer.Exception;
            return answer.IsCompleted;
        }

        /// <summary>The Package Manager has got something new to do.</summary>
        public static void AskAgain(string requestId)
        {
            Answers.Remove(requestId);
        }

        public static void Track(string requestId, IPackageRequest request)
        {
            Open[requestId] = request;
        }

        public static IPackageRequest? Find(string requestId)
        {
            return Open.TryGetValue(requestId, out var request) ? request : null;
        }

        public static void Forget(string requestId)
        {
            Open.Remove(requestId);
            Answers.Remove(requestId);
        }

        /// <summary>What a reload of the scripts does.</summary>
        internal static void Clear()
        {
            Open.Clear();
            Answers.Clear();
        }
    }

    internal sealed class UnityPackageClient : IPackageClient
    {
        public Task<IReadOnlyList<PackageDescription>> ListAsync(bool includeIndirect, CancellationToken cancellationToken)
        {
            return Await(Client.List(true, includeIndirect), r => r.Result.Select(Describe).ToList(), cancellationToken);
        }

        public Task<IReadOnlyList<PackageDescription>> SearchAllAsync(bool offline, CancellationToken cancellationToken)
        {
            return Await(Client.SearchAll(offline), r => r.Result.Select(DescribeHit).ToList(), cancellationToken);
        }

        public async Task<PackageDescription?> FindAsync(string id, CancellationToken cancellationToken)
        {
            var request = Client.Search(id);
            try
            {
                var found = await Await(request, r => r.Result.Select(DescribeHit).ToList(), cancellationToken);
                return found.FirstOrDefault();
            }
            catch (PackageRequestException) when (request.Error?.errorCode == ErrorCode.NotFound)
            {
                return null;
            }
        }

        public IPackageRequest AddAndRemove(IReadOnlyList<string> add, IReadOnlyList<string> remove)
        {
            return new Change(Client.AddAndRemove(add.ToArray(), remove.ToArray()));
        }

        public void Resolve()
        {
            Client.Resolve();
        }

        private static Task<IReadOnlyList<PackageDescription>> Await<T>(T request, Func<T, List<PackageDescription>> read, CancellationToken cancellationToken)
            where T : Request
        {
            var done = new TaskCompletionSource<IReadOnlyList<PackageDescription>>();

            void Watch()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    done.TrySetCanceled(cancellationToken);
                }
                else if (request.IsCompleted)
                {
                    if (request.Status == StatusCode.Success)
                    {
                        try
                        {
                            done.TrySetResult(read(request));
                        }
                        catch (Exception e)
                        {
                            done.TrySetException(e);
                        }
                    }
                    else
                    {
                        done.TrySetException(new PackageRequestException(request.Error?.message ?? "The Package Manager gave no reason."));
                    }
                }

                if (done.Task.IsCompleted)
                {
                    EditorApplication.update -= Watch;
                }
            }

            EditorApplication.update += Watch;
            Watch();
            return done.Task;
        }

        private static PackageDescription Describe(PackageInfo package)
        {
            var problems = (package.errors ?? Array.Empty<UnityEditor.PackageManager.Error>()).Select(e => e.message).ToList();
            return new PackageDescription
            {
                Name = package.name,
                DisplayName = package.displayName,
                Version = package.version,
                Source = package.source.ToString(),
                Direct = package.isDirectDependency,
                Location = LocationOf(package),
                Problems = problems.Count > 0 ? problems : null
            };
        }

        private static PackageDescription DescribeHit(PackageInfo package)
        {
            return new PackageDescription
            {
                Name = package.name,
                DisplayName = package.displayName,
                LatestVersion = package.versions?.latestCompatible is { Length: > 0 } latest ? latest : package.version,
                Source = package.source.ToString(),
                Description = package.description,
                Needs = package.dependencies?.Select(d => d.name + "@" + d.version).ToList()
            };
        }

        // The id of such a package is name@place.
        private static string? LocationOf(PackageInfo package)
        {
            if (package.source != PackageSource.Git && package.source != PackageSource.Local && package.source != PackageSource.LocalTarball)
            {
                return null;
            }

            var at = package.packageId.IndexOf('@');
            return at >= 0 ? package.packageId.Substring(at + 1) : package.packageId;
        }

        private sealed class Change : IPackageRequest
        {
            private readonly AddAndRemoveRequest _request;

            public Change(AddAndRemoveRequest request)
            {
                _request = request;
            }

            public bool IsDone => _request.IsCompleted;

            public string? Error => _request.Status == StatusCode.Failure ? _request.Error?.message ?? "The Package Manager gave no reason." : null;
        }
    }
}
