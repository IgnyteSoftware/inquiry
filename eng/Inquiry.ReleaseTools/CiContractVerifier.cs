using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Inquiry.ReleaseTools;

public static partial class CiContractVerifier
{
    private static readonly Dictionary<string, string> _approvedActions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["actions/checkout"] = "3d3c42e5aac5ba805825da76410c181273ba90b1",
        ["actions/setup-dotnet"] = "0f4a354dd5547a28c70b7853dbd95d5b67886e73",
        ["actions/upload-artifact"] = "cf430e030ddbb5b0abf93d22962f4752f3646cd9",
        ["actions/download-artifact"] = "9000827ccba6bdab643e8b6fd33ac0654aef8333",
        ["actions/attest-build-provenance"] = "4d101475d8b20a2381f78447822ac1eab6504dd8",
        ["actions/cache"] = "55cc8345863c7cc4c66a329aec7e433d2d1c52a9",
        ["lycheeverse/lychee-action"] = "e7477775783ea5526144ba13e8db5eec57747ce8"
    };

    private static readonly string[] _requiredJobIds =
        ["build-and-unit", "aot-smoke", "integration", "package-producer", "package-verifier", "docs"];
    // package-provenance is not required: fork pull requests cannot attest, so it is skipped there.
    private static readonly string[] _jobIds =
        ["build-and-unit", "aot-smoke", "integration", "package-producer", "package-provenance", "package-verifier", "docs", "ci-required-v1"];
    private const string TrustedProvenanceCondition =
        "vars.ENABLE_ATTESTATIONS == 'true' && (github.event_name != 'pull_request' || github.event.pull_request.head.repo.full_name == github.repository)";
    private static readonly string[] _integrationProviders =
        ["PostgreSql", "MySql", "MariaDb", "SqlServer", "Oracle"];
    private static readonly string[] _integrationTfms = ["net10.0", "net11.0"];

    public static void Verify(string repositoryRoot, string contractPath, string workflowPath)
    {
        var root = Path.GetFullPath(repositoryRoot);
        var contract = ReadContract(Path.GetFullPath(contractPath, root));
        var required = contract.RequiredJobs ?? throw new ReleaseVerificationException("CI contract requiredJobs must be an array.");
        Require(contract.SchemaVersion == "ci-required-v1", "CI contract schemaVersion must be ci-required-v1.");
        Require(required.Count == _requiredJobIds.Length && required.Select(job => job.Job).SequenceEqual(_requiredJobIds),
            "CI contract must declare the exact seven required jobs in canonical order.");

        var document = LoadYaml(Path.GetFullPath(workflowPath, root));
        var workflow = Map(document, "workflow", "name", "on", "permissions", "concurrency", "jobs");
        Require(Scalar(workflow["name"], "workflow.name") == "CI", "Workflow name must be CI.");
        VerifyTriggers(Map(workflow["on"], "workflow.on", "pull_request", "merge_group", "workflow_call", "workflow_dispatch"));
        VerifyConcurrency(Map(workflow["concurrency"], "workflow.concurrency", "group", "cancel-in-progress"));
        var permissions = Map(workflow["permissions"], "workflow.permissions", "contents");
        Require(Scalar(permissions["contents"], "workflow.permissions.contents") == "read", "Workflow contents permission must be read.");

        var jobs = Map(workflow["jobs"], "workflow.jobs", _jobIds);
        RequireSequence(jobs.Keys, _jobIds, "workflow jobs");
        foreach (var jobId in _jobIds)
        {
            VerifyJob(jobId, Map(jobs[jobId], $"job {jobId}"), required);
        }

        VerifyRequiredCommands(jobs, required);
        VerifyTestInventory(root, jobs);
    }

    private static void VerifyTestInventory(string root, Dictionary<string, YamlNode> jobs)
    {
        var commands = string.Join('\n', jobs.Values.SelectMany(node => Nodes(Map(node, "job")["steps"], "steps"))
            .Select(node => Map(node, "step"))
            .Where(step => step.ContainsKey("run"))
            .Select(step => Scalar(step["run"], "run")));
        var executed = _integrationProviders.SelectMany(provider =>
            {
                var expanded = commands.Replace("${{ matrix.provider }}", provider, StringComparison.Ordinal);
                var fromProjects = DotnetTestProjectRegex().Matches(expanded)
                    .Select(match => match.Groups[1].Value);
                var fromAssemblies = DotnetTestAssemblyRegex().Matches(expanded)
                    .Select(match => $"tests/{match.Groups[1].Value}/{match.Groups[1].Value}.csproj");
                return fromProjects.Concat(fromAssemblies);
            })
            .ToHashSet(StringComparer.Ordinal);
        var nonTestProjects = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tests/Inquiry.IntegrationTesting/Inquiry.IntegrationTesting.csproj"] = "support library",
            ["tests/Inquiry.Oracle.UnsupportedFixtures/Inquiry.Oracle.UnsupportedFixtures.csproj"] = "generator fixture library"
        };
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var projects = Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", options)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
                .Any(segment => segment is "bin" or "obj"))
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'),
                System.Xml.Linq.XDocument.Load, StringComparer.Ordinal);
        Require(projects.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(executed.Concat(nonTestProjects.Keys)),
            "Test project inventory differs from required CI. Classify each project as a runnable suite, support library, or smoke executable.");
        foreach (var (path, project) in projects)
        {
            var hasTestSdk = project.Descendants("PackageReference")
                .Any(reference => (string?)reference.Attribute("Include") == "Microsoft.NET.Test.Sdk");
            Require(hasTestSdk == executed.Contains(path),
                $"Test SDK classification for {path} disagrees with required CI.");
        }
    }

    private static void VerifyTriggers(Dictionary<string, YamlNode> triggers)
    {
        // No push trigger: the identical matrix already gated the pull request (and merge group),
        // so a post-merge rerun only duplicates spend. Direct pushes to main are excluded by branch
        // rulesets, and release.yml independently re-verifies the package contract on every push.
        var pullRequest = Map(triggers["pull_request"], "pull_request", "branches");
        RequireSequence(Sequence(pullRequest["branches"], "pull_request.branches"), ["main"], "pull_request branches");
        Require(IsNull(triggers["merge_group"]), "merge_group must not be narrowed by filters.");
        Require(IsNull(triggers["workflow_call"]), "Release CI must use the same unconditional contract.");
        Require(IsNull(triggers["workflow_dispatch"]), "Manual CI must use the same unconditional contract.");
    }

    private static void VerifyConcurrency(Dictionary<string, YamlNode> concurrency)
    {
        // Superseded pushes to a PR cancel their in-flight run; merge-group runs must never be
        // cancelled because the queue's verdict is the merge gate.
        Require(Scalar(concurrency["group"], "concurrency.group") == "ci-${{ github.event.pull_request.number || github.ref }}",
            "Concurrency group must partition pull request runs by number and other runs by ref.");
        Require(Scalar(concurrency["cancel-in-progress"], "concurrency.cancel-in-progress") == "${{ github.event_name == 'pull_request' }}",
            "Only pull request runs may be cancelled by newer pushes.");
    }

    private static void VerifyJob(string jobId, Dictionary<string, YamlNode> job, IReadOnlyList<CiRequiredJob> contract)
    {
        var allowed = jobId switch
        {
            "build-and-unit" => new[] { "runs-on", "timeout-minutes", "outputs", "steps" },
            "integration" => new[] { "needs", "runs-on", "timeout-minutes", "env", "strategy", "steps" },
            "package-producer" => new[] { "runs-on", "timeout-minutes", "permissions", "outputs", "steps" },
            "package-provenance" => new[] { "if", "needs", "runs-on", "timeout-minutes", "permissions", "steps" },
            "package-verifier" => new[] { "needs", "runs-on", "timeout-minutes", "permissions", "steps" },
            "ci-required-v1" => new[] { "name", "if", "needs", "runs-on", "timeout-minutes", "steps" },
            "aot-smoke" or "docs" => new[] { "runs-on", "timeout-minutes", "steps" },
            _ => new[] { "runs-on", "steps" }
        };
        RequireNoUnknown(job, $"job {jobId}", allowed);
        Require(Scalar(job["runs-on"], $"{jobId}.runs-on") == "blacksmith-2vcpu-ubuntu-2404", $"{jobId} must run on blacksmith-2vcpu-ubuntu-2404.");
        Require(!job.ContainsKey("continue-on-error"), $"{jobId} must not continue on error.");

        if (jobId == "integration")
        {
            var environment = Map(job["env"], "integration.env", "INQUIRY_REQUIRE_DOCKER", "TESTCONTAINERS_RYUK_DISABLED");
            Require(Scalar(environment["INQUIRY_REQUIRE_DOCKER"], "integration.env.INQUIRY_REQUIRE_DOCKER") == "1",
                "Integration jobs must fail closed when Docker is unavailable.");
            // Ryuk is pointless on ephemeral runners and its pull is the matrix's only
            // registry-1.docker.io dependency — a recurring source of flaky legs.
            Require(Scalar(environment["TESTCONTAINERS_RYUK_DISABLED"], "integration.env.TESTCONTAINERS_RYUK_DISABLED") == "true",
                "Integration jobs must disable the Testcontainers resource reaper to avoid Docker Hub pulls.");
            var strategy = Map(job["strategy"], "integration.strategy", "fail-fast", "matrix");
            Require(Scalar(strategy["fail-fast"], "integration.strategy.fail-fast") == "false", "Integration matrix must fail-fast false.");
            var matrix = Map(strategy["matrix"], "integration.strategy.matrix", "provider");
            var requiredMatrix = contract.Single(item => item.Job == "integration").Matrix;
            Require(requiredMatrix is not null, "CI contract integration matrix must be an object.");
            var hasProviders = requiredMatrix!.TryGetValue("provider", out var requiredProviders);
            var hasTfms = requiredMatrix.TryGetValue("tfm", out var requiredTfms);
            Require(requiredMatrix.Count == 2 && hasProviders && hasTfms
                    && requiredProviders is not null && requiredTfms is not null,
                "CI contract integration matrix must contain exactly the non-null provider and tfm keys.");
            RequireSequence(requiredProviders!, _integrationProviders, "CI contract integration providers");
            RequireSequence(requiredTfms!, _integrationTfms, "CI contract integration TFMs");
            RequireSequence(Sequence(matrix["provider"], "integration.matrix.provider"), requiredProviders!, "integration providers");
            Require(Sequence(matrix["provider"], "integration.matrix.provider").Length == 5,
                "Integration matrix must contain exactly 5 provider legs covering both net10.0 and net11.0.");
        }
        else
        {
            Require(!job.ContainsKey("strategy"), $"{jobId} must not define a strategy or hidden matrix.");
        }

        if (jobId == "integration")
        {
            RequireSequence(Sequence(job["needs"], "integration.needs"), ["build-and-unit"], "integration needs");
        }
        else if (jobId == "package-verifier")
        {
            RequireSequence(Sequence(job["needs"], "package-verifier.needs"), ["package-producer"], "package-verifier needs");
        }
        else if (jobId == "package-provenance")
        {
            RequireSequence(Sequence(job["needs"], "package-provenance.needs"), ["package-producer"], "package-provenance needs");
            Require(Scalar(job["if"], "package-provenance.if") == TrustedProvenanceCondition,
                "Provenance must run only in trusted contexts: never for fork pull requests.");
        }
        else if (jobId == "ci-required-v1")
        {
            Require(Scalar(job["name"], "ci-required-v1.name") == "ci-required-v1", "Aggregator name must be ci-required-v1.");
            Require(Scalar(job["if"], "ci-required-v1.if") == "always()", "Aggregator must use if: always().");
            RequireSequence(Sequence(job["needs"], "ci-required-v1.needs"), _requiredJobIds, "aggregator needs");
        }
        else
        {
            Require(!job.ContainsKey("needs") && !job.ContainsKey("if"), $"{jobId} must be an unconditional independent required job.");
        }

        var steps = Nodes(job["steps"], $"{jobId}.steps");
        Require(steps.Length > 0, $"{jobId} must contain steps.");
        foreach (var (node, index) in steps.Select((node, index) => (node, index)))
        {
            var step = Map(node, $"{jobId}.steps[{index}]");
            RequireNoUnknown(step, $"{jobId}.steps[{index}]", "name", "id", "uses", "with", "run", "env", "shell", "if");
            Require(!step.ContainsKey("continue-on-error"), $"{jobId}.steps[{index}] must not continue on error.");
            Require(step.ContainsKey("uses") ^ step.ContainsKey("run"), $"{jobId}.steps[{index}] must have exactly one of uses or run.");
            if (step.TryGetValue("uses", out var usesNode))
            {
                VerifyAction(Scalar(usesNode, $"{jobId}.steps[{index}].uses"), step, jobId);
            }

            if (step.TryGetValue("if", out var ifNode))
            {
                var condition = Scalar(ifNode, $"{jobId}.steps[{index}].if");
                var name = step.TryGetValue("name", out var nameNode) ? Scalar(nameNode, "step.name") : string.Empty;
                var approved = (name.StartsWith("Upload ", StringComparison.Ordinal) && condition == "always()")
                    || (jobId == "integration" && name is "Build pinned SQL Server full-text image" or "Preflight SQL Server image runtime user"
                        && condition == "matrix.provider == 'SqlServer'");
                Require(approved, $"Unapproved conditional step in {jobId}: {name}.");
            }

            VerifyStepMappings(jobId, index, step);
        }

        var expectedActions = jobId switch
        {
            "build-and-unit" => new[] { "actions/checkout", "actions/setup-dotnet", "actions/cache", "actions/upload-artifact", "actions/upload-artifact" },
            "aot-smoke" => new[] { "actions/checkout", "actions/setup-dotnet", "actions/cache" },
            "integration" => new[] { "actions/checkout", "actions/setup-dotnet", "actions/download-artifact", "actions/upload-artifact" },
            "package-producer" => new[] { "actions/checkout", "actions/setup-dotnet", "actions/cache", "actions/upload-artifact" },
            // No checkout or SDK: the job holding the OIDC token must not run repository code.
            "package-provenance" => new[] { "actions/download-artifact", "actions/attest-build-provenance" },
            "package-verifier" => new[] { "actions/checkout", "actions/setup-dotnet", "actions/cache", "actions/download-artifact", "actions/upload-artifact" },
            "docs" => new[] { "actions/checkout", "actions/setup-dotnet", "actions/cache", "actions/cache", "lycheeverse/lychee-action" },
            _ => []
        };
        var actualActions = steps.Select(step => Map(step, "step"))
            .Where(step => step.TryGetValue("uses", out _))
            .Select(step => Scalar(step["uses"], "step.uses").Split('@')[0])
            .ToArray();
        RequireSequence(actualActions, expectedActions, $"{jobId} action sequence");

        if (jobId == "build-and-unit")
        {
            var outputs = Map(job["outputs"], "build-and-unit.outputs", "integration-bins-artifact-id");
            Require(Scalar(outputs["integration-bins-artifact-id"], "integration-bins-artifact-id")
                    == "${{ steps.upload-integration-bins.outputs.artifact-id }}",
                "build-and-unit outputs must be bound to the immutable integration-bins upload identity.");
        }
        if (jobId == "package-producer")
        {
            var producerPermissions = Map(job["permissions"], "package-producer.permissions", "contents");
            Require(Scalar(producerPermissions["contents"], "permissions.contents") == "read",
                "Package producer permissions must be exactly contents:read.");
            var outputs = Map(job["outputs"], "package-producer.outputs", "artifact-id", "artifact-digest");
            Require(Scalar(outputs["artifact-id"], "artifact-id") == "${{ steps.upload.outputs.artifact-id }}"
                && Scalar(outputs["artifact-digest"], "artifact-digest") == "${{ steps.upload.outputs.artifact-digest }}",
                "Package producer outputs must be bound to the immutable upload identity.");
        }
        if (jobId == "package-provenance")
        {
            var provenancePermissions = Map(job["permissions"], "package-provenance.permissions", "attestations", "contents", "id-token");
            Require(Scalar(provenancePermissions["attestations"], "permissions.attestations") == "write"
                && Scalar(provenancePermissions["contents"], "permissions.contents") == "read"
                && Scalar(provenancePermissions["id-token"], "permissions.id-token") == "write",
                "Package provenance permissions must be attestations:write, contents:read, and id-token:write.");
        }
        if (jobId == "package-verifier")
        {
            var permissions = Map(job["permissions"], "package-verifier.permissions", "actions", "contents");
            Require(Scalar(permissions["actions"], "permissions.actions") == "read"
                && Scalar(permissions["contents"], "permissions.contents") == "read",
                "Package verifier permissions must be actions:read and contents:read.");
        }
        if (jobId == "ci-required-v1")
        {
            var aggregatorStep = Map(steps.Single(), "ci-required-v1 step", "name", "env", "run");
            var env = Map(aggregatorStep["env"], "ci-required-v1.env",
                "BUILD_AND_UNIT_RESULT", "AOT_SMOKE_RESULT", "INTEGRATION_RESULT", "PACKAGE_PRODUCER_RESULT", "PACKAGE_VERIFIER_RESULT", "DOCS_RESULT");
            var expected = _requiredJobIds.ToDictionary(
                item => item.Replace('-', '_').ToUpperInvariant() + "_RESULT",
                item => $"${{{{ needs.{item}.result }}}}",
                StringComparer.Ordinal);
            Require(env.All(pair => Scalar(pair.Value, $"aggregator.env.{pair.Key}") == expected[pair.Key]),
                "Aggregator result environment must bind every exact required-job result.");
        }
    }

    private const string PackageConsumerCommand = "./tests/Inquiry.PackageSmoke/run.ps1 -BundlePath .artifacts/downloaded -ResultsPath \"$env:RUNNER_TEMP/package-consumers\" -Commit ((git rev-parse HEAD).Trim())";

    private static void VerifyRequiredCommands(Dictionary<string, YamlNode> jobs, IReadOnlyList<CiRequiredJob> contract)
    {
        var integrationTfms = contract.Single(item => item.Job == "integration").Matrix!["tfm"];
        var providerTestLines = string.Join('\n', integrationTfms.Select(tfm =>
            $"dotnet test \"tests/Inquiry.${{{{ matrix.provider }}}}.Tests/bin/Release/{tfm}/Inquiry.${{{{ matrix.provider }}}}.Tests.dll\" --logger \"trx;LogFileName=${{{{ matrix.provider }}}}-{tfm}.trx\" --results-directory test-results || status=1"));
        var sqlServerBenchmarkTestLines = string.Join('\n', integrationTfms.Select(tfm =>
            $"  dotnet test tests/Inquiry.Benchmarks.SqlServer.Tests/bin/Release/{tfm}/Inquiry.Benchmarks.SqlServer.Tests.dll --logger \"trx;LogFileName=SqlServer-collection-{tfm}.trx\" --results-directory test-results || status=1"));
        var expectedIntegrationCommand =
            "tar --zstd -xf \"integration-bins/${{ matrix.provider }}.tar.zst\"\n"
            + "status=0\n"
            + providerTestLines + "\n"
            + "if [ \"${{ matrix.provider }}\" = \"SqlServer\" ]; then\n"
            + sqlServerBenchmarkTestLines + "\n"
            + "fi\n"
            + "exit \"$status\"";
        const string expectedPackageIntegrationBinsCommand =
            "mkdir -p integration-bins\n"
            + "for provider in PostgreSql MySql MariaDb Oracle; do\n"
            + "  tar --zstd -cf \"integration-bins/$provider.tar.zst\" \"tests/Inquiry.$provider.Tests/bin/Release\"\n"
            + "done\n"
            + "tar --zstd -cf integration-bins/SqlServer.tar.zst tests/Inquiry.SqlServer.Tests/bin/Release tests/Inquiry.Benchmarks.SqlServer.Tests/bin/Release";
        const string expectedFtsBuildCommand =
            "fts_hash=\"$(sha256sum tests/Inquiry.SqlServer.Tests/Fixtures/SqlServerFts.Dockerfile | awk '{print $1}')\"\n"
            + "cached_hash=\"$(docker image inspect --format '{{index .Config.Labels \"inquiry.fts.dockerfile.sha256\"}}' inquiry-sqlserver-fts:2022-cu14 2>/dev/null || true)\"\n"
            + "if [ \"$cached_hash\" != \"$fts_hash\" ]; then\n"
            + "  docker build --file tests/Inquiry.SqlServer.Tests/Fixtures/SqlServerFts.Dockerfile --label \"inquiry.fts.dockerfile.sha256=$fts_hash\" --tag inquiry-sqlserver-fts:2022-cu14 .\n"
            + "fi";

        RequireRuns(jobs, "build-and-unit",
            "dotnet restore Inquiry.slnx",
            "dotnet build Inquiry.slnx --configuration Release --no-restore --warnaserror",
            "Configuration=Release dotnet format whitespace Inquiry.slnx --no-restore --verify-no-changes",
            "dotnet run --project eng/Inquiry.ReleaseTools/Inquiry.ReleaseTools.csproj --configuration Release --no-build -- verify-manifest . eng/release-manifest.json\ndotnet run --project eng/Inquiry.ReleaseTools/Inquiry.ReleaseTools.csproj --configuration Release --no-build -- verify-ci . eng/ci-required-v1.json .github/workflows/ci.yml\ndotnet test tests/Inquiry.ReleaseTools.Tests/Inquiry.ReleaseTools.Tests.csproj --configuration Release --no-build",
            "dotnet test tests/Inquiry.Benchmarks.Contracts.Tests/Inquiry.Benchmarks.Contracts.Tests.csproj -c Release --no-build --logger \"trx;LogFilePrefix=benchmark-contracts\" --results-directory test-results\ndotnet test tests/Inquiry.Generators.Tests/Inquiry.Generators.Tests.csproj -c Release --no-build --logger \"trx;LogFilePrefix=generators\" --results-directory test-results\ndotnet test tests/Inquiry.Tests/Inquiry.Tests.csproj -c Release --no-build --logger \"trx;LogFilePrefix=unit\" --results-directory test-results\ndotnet test tests/Inquiry.Sqlite.Tests/Inquiry.Sqlite.Tests.csproj -c Release --no-build --logger \"trx;LogFilePrefix=sqlite\" --results-directory test-results\ndotnet test tests/Inquiry.Aspire.Tests/Inquiry.Aspire.Tests.csproj -c Release --no-build --logger \"trx;LogFilePrefix=aspire\" --results-directory test-results\ndotnet test tests/Inquiry.Benchmarks.SelectedStrategy.Tests/Inquiry.Benchmarks.SelectedStrategy.Tests.csproj -c Release --no-build --logger \"trx;LogFilePrefix=selected-strategy\" --results-directory test-results",
            expectedPackageIntegrationBinsCommand);
        RequireRuns(jobs, "aot-smoke",
            "dotnet restore samples/Inquiry.AotSmoke/Inquiry.AotSmoke.csproj",
            "dotnet publish samples/Inquiry.AotSmoke/Inquiry.AotSmoke.csproj -c Release -r linux-x64 --no-restore -o aot-out",
            "out=$(./aot-out/Inquiry.AotSmoke)\necho \"$out\"\necho \"$out\" | grep -q \"AOT-SMOKE-OK\"");
        RequireRuns(jobs, "integration",
            expectedFtsBuildCommand,
            "uid=\"$(docker run --rm --entrypoint /usr/bin/id inquiry-sqlserver-fts:2022-cu14 -u)\"\ntest -n \"$uid\"\ntest \"$uid\" != \"0\"\necho \"SQL Server image runtime UID: $uid\"",
            expectedIntegrationCommand);
        RequireRuns(jobs, "package-producer",
            "./eng/pack-release.ps1 -OutputPath \"$env:RUNNER_TEMP/package-contract\" -Commit ((git rev-parse HEAD).Trim())",
            "test -n \"$ARTIFACT_ID\"\necho \"$ARTIFACT_DIGEST\" | grep -Eq '^[0-9a-f]{64}$'");
        RequireRuns(jobs, "package-provenance");
        RequireRuns(jobs, "package-verifier",
            "echo \"$ARTIFACT_ID\" | grep -Eq '^[0-9]+$'\necho \"$ARTIFACT_DIGEST\" | grep -Eq '^[0-9a-f]{64}$'\ncurl --fail --silent --show-error --retry 3 --max-redirs 0 \\\n  --header \"Authorization: Bearer $GH_TOKEN\" \\\n  --header \"X-GitHub-Api-Version: 2022-11-28\" \\\n  \"$GITHUB_API_URL/repos/$GITHUB_REPOSITORY/actions/artifacts/$ARTIFACT_ID/zip\" \\\n  --dump-header artifact.headers --output /dev/null\nartifact_url=\"$(sed -n 's/^location: //Ip' artifact.headers | tr -d '\\r')\"\ncase \"$artifact_url\" in https://*) ;; *) exit 1 ;; esac\ncurl --fail --location --retry 3 --proto '=https' --proto-redir '=https' \\\n  \"$artifact_url\" --output artifact.zip\necho \"$ARTIFACT_DIGEST  artifact.zip\" | sha256sum --check --strict",
            "echo \"$ARTIFACT_DIGEST\" | grep -Eq '^[0-9a-f]{64}$'\ndotnet run --project eng/Inquiry.ReleaseTools/Inquiry.ReleaseTools.csproj --configuration Release -- verify-bundle . eng/release-manifest.json .artifacts/downloaded \"$(git rev-parse HEAD)\"",
            "if ! { command -v clang >/dev/null 2>&1 || command -v gcc >/dev/null 2>&1; } || ! dpkg -s zlib1g-dev >/dev/null 2>&1; then\n  sudo apt-get update && sudo apt-get install -y --no-install-recommends clang zlib1g-dev\nfi",
            PackageConsumerCommand);
        RequireRuns(jobs, "docs",
            "if ! command -v docfx >/dev/null 2>&1 || ! docfx --version | grep -Eq '^2\\.78\\.5(\\+|$)'; then\n  dotnet tool update --global docfx --version 2.78.5\nfi",
            "docfx docs/site/docfx.json --warningsAsErrors");
        RequireRuns(jobs, "ci-required-v1",
            "test \"$BUILD_AND_UNIT_RESULT\" = success\ntest \"$AOT_SMOKE_RESULT\" = success\ntest \"$INTEGRATION_RESULT\" = success\ntest \"$PACKAGE_PRODUCER_RESULT\" = success\ntest \"$PACKAGE_VERIFIER_RESULT\" = success\ntest \"$DOCS_RESULT\" = success");

        var workflowText = string.Join('\n', jobs.Values.Select(node => node.ToString()));
        Require(!workflowText.Contains("dotnet nuget push", StringComparison.OrdinalIgnoreCase), "Normal CI must not publish packages.");
    }

    private static void RequireRuns(Dictionary<string, YamlNode> jobs, string jobId, params string[] expected)
    {
        var job = Map(jobs[jobId], jobId);
        var actual = Nodes(job["steps"], $"{jobId}.steps")
            .Select(step => Map(step, "step"))
            .Where(step => step.TryGetValue("run", out _))
            .Select(step => NormalizeRun(Scalar(step["run"], "step.run")))
            .ToArray();
        RequireSequence(actual, expected.Select(NormalizeRun), $"{jobId} commands");
    }

    private static void VerifyAction(string uses, Dictionary<string, YamlNode> step, string jobId)
    {
        var separator = uses.LastIndexOf('@');
        Require(separator > 0, $"Invalid GitHub Action reference: {uses}.");
        var repository = uses[..separator];
        var reference = uses[(separator + 1)..];
        Require(_approvedActions.TryGetValue(repository, out var approved) && reference == approved,
            $"GitHub Action is not on the exact approved Node 24 SHA allowlist: {uses}.");
        Require(!step.ContainsKey("env"), $"Action {repository} must not receive step environment overrides.");
        if (repository == "actions/checkout")
        {
            if (jobId == "package-producer")
            {
                Require(step.TryGetValue("with", out var withNode), "The package producer checkout must fetch the immutable full history.");
                var with = Map(withNode!, "checkout.with", "fetch-depth");
                Require(Scalar(with["fetch-depth"], "checkout.fetch-depth") == "0",
                    "Only the package producer checkout may use exact fetch-depth: 0.");
            }
            else
            {
                Require(!step.ContainsKey("with"), $"{jobId} checkout must not declare repository, ref, path, fetch-depth, or other inputs.");
            }
        }
        else if (repository == "actions/setup-dotnet")
        {
            Require(step.TryGetValue("with", out var withNode), "setup-dotnet must declare its exact SDK input.");
            if (jobId == "aot-smoke")
            {
                var with = Map(withNode!, "setup-dotnet.with", "global-json-file");
                Require(Scalar(with["global-json-file"], "setup-dotnet.global-json-file") == "global.json",
                    "aot-smoke setup-dotnet must install the SDK pinned in global.json.");
            }
            else
            {
                var with = Map(withNode!, "setup-dotnet.with", "global-json-file", "dotnet-version");
                Require(Scalar(with["global-json-file"], "setup-dotnet.global-json-file") == "global.json",
                    $"{jobId} setup-dotnet must install the SDK pinned in global.json.");
                var expectedVersions = jobId == "docs" ? "10.0.x" : "10.0.x\n11.0.x";
                Require(NormalizeRun(Scalar(with["dotnet-version"], "setup-dotnet.dotnet-version")) == expectedVersions,
                    $"{jobId} setup-dotnet SDK inputs drifted.");
            }
        }
        else if (repository == "actions/cache")
        {
            Require(step.TryGetValue("with", out var withNode), "Cache step must declare its exact contract.");
            var stepName = step.TryGetValue("name", out var nameNode) ? Scalar(nameNode, "cache.name") : string.Empty;
            if (jobId == "docs" && stepName == "Cache DocFX")
            {
                var with = Map(withNode!, "cache.with", "path", "key");
                Require(Scalar(with["path"], "cache.path") == "~/.dotnet/tools"
                    && Scalar(with["key"], "cache.key") == "docfx-linux-2.78.5",
                    "DocFX tool cache contract drifted.");
            }
            else if (jobId == "build-and-unit" && stepName == "Cache NuGet packages")
            {
                var with = Map(withNode!, "cache.with", "path", "key");
                Require(Scalar(with["path"], "cache.path") == "~/.nuget/packages"
                    && Scalar(with["key"], "cache.key") == "nuget-full-linux-${{ hashFiles('Directory.Packages.props', '**/packages.lock.json') }}",
                    "build-and-unit NuGet cache contract drifted.");
            }
            else if (jobId is "aot-smoke" or "package-producer" or "package-verifier" or "docs"
                && stepName == "Cache NuGet packages")
            {
                var with = Map(withNode!, "cache.with", "path", "key", "restore-keys");
                Require(Scalar(with["path"], "cache.path") == "~/.nuget/packages"
                    && Scalar(with["key"], "cache.key") == $"nuget-{jobId}-linux-${{{{ hashFiles('Directory.Packages.props', '**/packages.lock.json') }}}}"
                    && Scalar(with["restore-keys"], "cache.restore-keys") == "nuget-full-linux-${{ hashFiles('Directory.Packages.props', '**/packages.lock.json') }}",
                    $"{jobId} NuGet cache contract drifted.");
            }
            else
            {
                throw new ReleaseVerificationException($"Unapproved cache step in {jobId}: {stepName}.");
            }
        }
        else if (repository == "actions/upload-artifact")
        {
            Require(step.TryGetValue("with", out var withNode), "Artifact upload must declare its exact contract.");
            var stepName = step.TryGetValue("name", out var nameNode) ? Scalar(nameNode, "upload.name") : string.Empty;
            if (jobId == "build-and-unit" && stepName == "Upload compiled integration test suites")
            {
                Require(step.TryGetValue("id", out var idNode) && Scalar(idNode, "upload.id") == "upload-integration-bins",
                    "Integration binaries upload must expose exact step id upload-integration-bins.");
                var with = Map(withNode!, "upload-artifact.with", "name", "path", "compression-level", "if-no-files-found", "retention-days");
                Require(Scalar(with["name"], "upload.name") == "integration-bins-${{ github.sha }}-${{ github.run_attempt }}"
                    && Scalar(with["path"], "upload.path") == "integration-bins/"
                    && Scalar(with["compression-level"], "upload.compression-level") == "0"
                    && Scalar(with["if-no-files-found"], "upload.if-no-files-found") == "error"
                    && Scalar(with["retention-days"], "upload.retention-days") == "7",
                    "Integration binaries upload contract drifted.");
            }
            else
            {
                var with = Map(withNode!, "upload-artifact.with", "name", "path", "if-no-files-found", "retention-days");
                Require(Scalar(with["if-no-files-found"], "upload.if-no-files-found") == "error", "Artifact upload must fail when files are absent.");
                var expectedRetention = jobId is "package-producer" or "package-verifier" ? "30" : "7";
                Require(Scalar(with["retention-days"], "upload.retention-days") == expectedRetention, "Artifact retention contract drifted.");
                var expectedName = jobId switch
                {
                    "build-and-unit" => "unit-test-results",
                    "integration" => "integration-test-results-${{ matrix.provider }}",
                    "package-verifier" => "package-consumers-${{ github.sha }}-${{ github.run_attempt }}",
                    _ => "package-contract-${{ github.sha }}-${{ github.run_attempt }}"
                };
                var expectedPath = jobId switch
                {
                    "package-producer" => "${{ runner.temp }}/package-contract/",
                    "package-verifier" => "${{ runner.temp }}/package-consumers/",
                    _ => "test-results/"
                };
                Require(Scalar(with["name"], "upload.name") == expectedName && Scalar(with["path"], "upload.path") == expectedPath,
                    "Artifact upload name/path contract drifted.");
            }
        }
        else if (repository == "actions/attest-build-provenance")
        {
            Require(step.TryGetValue("with", out var withNode), "Provenance attestation must declare its exact contract.");
            var with = Map(withNode!, "attest-build-provenance.with", "subject-path");
            Require(Scalar(with["subject-path"], "attest.subject-path") == ".artifacts/downloaded/*.nupkg",
                "Provenance attestation subject-path must target the exact downloaded package glob.");
        }
        else if (repository == "lycheeverse/lychee-action")
        {
            Require(step.TryGetValue("with", out var withNode), "Link validation must declare its exact contract.");
            var with = Map(withNode!, "lychee-action.with", "args", "fail");
            Require(Scalar(with["args"], "lychee.args") == "--offline --no-progress --exclude 'Inquiry\\.Sqlite\\.html$' docs/site/_site"
                && Scalar(with["fail"], "lychee.fail") == "true",
                "Link validation must check every local link and keep only the exact empty-namespace exclusion.");
        }
        else if (repository == "actions/download-artifact")
        {
            Require(step.TryGetValue("with", out var withNode), "Artifact download must declare its exact contract.");
            var with = Map(withNode!, "download-artifact.with", "artifact-ids", "path", "merge-multiple");
            if (jobId == "integration")
            {
                Require(Scalar(with["artifact-ids"], "download.artifact-ids") == "${{ needs.build-and-unit.outputs.integration-bins-artifact-id }}"
                    && Scalar(with["path"], "download.path") == "integration-bins"
                    && Scalar(with["merge-multiple"], "download.merge-multiple") == "true",
                    "Integration artifact download must use the immutable build-and-unit ID and exact extraction path.");
            }
            else
            {
                Require(Scalar(with["artifact-ids"], "download.artifact-ids") == "${{ needs.package-producer.outputs.artifact-id }}"
                    && Scalar(with["path"], "download.path") == ".artifacts/downloaded"
                    && Scalar(with["merge-multiple"], "download.merge-multiple") == "true",
                    "Artifact download must use the immutable producer ID and exact verifier path.");
            }
        }
    }

    private static void VerifyStepMappings(
        string jobId,
        int stepIndex,
        Dictionary<string, YamlNode> step)
    {
        if (step.ContainsKey("uses"))
        {
            Require(!step.ContainsKey("shell"), $"Action step {jobId}[{stepIndex}] must not declare a shell.");
            return;
        }

        Require(!step.ContainsKey("with"), $"Run step {jobId}[{stepIndex}] must not declare action inputs.");
        var run = NormalizeRun(Scalar(step["run"], $"{jobId}[{stepIndex}].run"));
        if ((jobId == "package-producer"
            && run == "./eng/pack-release.ps1 -OutputPath \"$env:RUNNER_TEMP/package-contract\" -Commit ((git rev-parse HEAD).Trim())")
            || (jobId == "package-verifier" && run == PackageConsumerCommand))
        {
            Require(step.TryGetValue("shell", out var shellNode)
                && Scalar(shellNode, $"{jobId}[{stepIndex}].shell") == "pwsh",
                "Package scripts must use the exact pwsh shell.");
        }
        else
        {
            Require(!step.ContainsKey("shell"), $"Run step {jobId}[{stepIndex}] has an unapproved shell override.");
        }

        var name = step.TryGetValue("name", out var nameNode) ? Scalar(nameNode, $"{jobId}[{stepIndex}].name") : string.Empty;
        IReadOnlyDictionary<string, string>? expected = (jobId, name) switch
        {
            ("integration", var value) when value.StartsWith("Integration tests (", StringComparison.Ordinal) =>
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["INQUIRY_SQLSERVER_IMAGE"] = "${{ matrix.provider == 'SqlServer' && 'inquiry-sqlserver-fts:2022-cu14' || '' }}"
                },
            ("package-producer", "Validate immutable artifact identity") =>
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ARTIFACT_ID"] = "${{ steps.upload.outputs.artifact-id }}",
                    ["ARTIFACT_DIGEST"] = "${{ steps.upload.outputs.artifact-digest }}"
                },
            ("package-verifier", "Verify the stored artifact archive digest") =>
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ARTIFACT_ID"] = "${{ needs.package-producer.outputs.artifact-id }}",
                    ["ARTIFACT_DIGEST"] = "${{ needs.package-producer.outputs.artifact-digest }}",
                    ["GH_TOKEN"] = "${{ github.token }}"
                },
            ("package-verifier", "Validate producer digest identity and downloaded bytes") =>
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ARTIFACT_DIGEST"] = "${{ needs.package-producer.outputs.artifact-digest }}"
                },
            ("ci-required-v1", "Enforce every required job and matrix leg") => _requiredJobIds.ToDictionary(
                item => item.Replace('-', '_').ToUpperInvariant() + "_RESULT",
                item => $"${{{{ needs.{item}.result }}}}", StringComparer.Ordinal),
            _ => null
        };

        if (expected is null)
        {
            Require(!step.ContainsKey("env"), $"Run step {jobId}[{stepIndex}] has an unapproved environment mapping.");
            return;
        }

        Require(step.TryGetValue("env", out var environmentNode), $"Run step {jobId}[{stepIndex}] is missing its exact environment mapping.");
        var environment = Map(environmentNode!, $"{jobId}[{stepIndex}].env", expected.Keys.ToArray());
        Require(environment.All(pair => Scalar(pair.Value, $"{jobId}[{stepIndex}].env.{pair.Key}") == expected[pair.Key]),
            $"Run step {jobId}[{stepIndex}] environment mapping drifted.");
        Require(!environment.ContainsKey("INQUIRY_REQUIRE_DOCKER"),
            "Integration Docker enforcement is job-owned and cannot be overridden by a step.");
    }

    private static YamlNode LoadYaml(string path)
    {
        try
        {
            using var reader = File.OpenText(path);
            var yaml = new YamlStream();
            yaml.Load(reader);
            Require(yaml.Documents.Count == 1, "CI workflow must contain exactly one YAML document.");
            ValidateCanonicalYaml(yaml.Documents[0].RootNode);
            return yaml.Documents[0].RootNode;
        }
        catch (Exception exception) when (exception is YamlException or ArgumentException)
        {
            throw new ReleaseVerificationException($"CI workflow is invalid YAML: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ReleaseVerificationException($"Could not read CI workflow '{path}': {exception.Message}");
        }
    }

    private static void ValidateCanonicalYaml(YamlNode node)
    {
        Require(node.NodeType != YamlNodeType.Alias, "CI workflow must not use YAML aliases.");
        Require(node.Anchor.IsEmpty, "CI workflow must not use YAML anchors.");
        Require(node.Tag.IsEmpty, "CI workflow must not use explicit YAML tags.");
        if (node is YamlScalarNode scalar)
        {
            Require(scalar.Style is ScalarStyle.Plain or ScalarStyle.Literal,
                "CI workflow scalars must use canonical plain or literal style; quoted and folded scalars are forbidden.");
        }
        foreach (var child in node.AllNodes.Skip(1))
        {
            Require(child.NodeType != YamlNodeType.Alias, "CI workflow must not use YAML aliases.");
            Require(child.Anchor.IsEmpty, "CI workflow must not use YAML anchors.");
            Require(child.Tag.IsEmpty, "CI workflow must not use explicit YAML tags.");
            if (child is YamlScalarNode childScalar)
            {
                Require(childScalar.Style is ScalarStyle.Plain or ScalarStyle.Literal,
                    "CI workflow scalars must use canonical plain or literal style; quoted and folded scalars are forbidden.");
            }
        }
    }

    private static CiRequiredContract ReadContract(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, ReleaseJsonContext.Default.CiRequiredContract)
                ?? throw new ReleaseVerificationException("The CI contract is empty.");
        }
        catch (JsonException exception)
        {
            throw new ReleaseVerificationException($"The CI contract is invalid JSON: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ReleaseVerificationException($"Could not read CI contract '{path}': {exception.Message}");
        }
    }

    private static Dictionary<string, YamlNode> Map(YamlNode node, string context, params string[] exactKeys)
    {
        Require(node is YamlMappingNode, $"{context} must be a mapping.");
        var result = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
        foreach (var pair in ((YamlMappingNode)node).Children)
        {
            var key = Scalar(pair.Key, $"{context} key");
            Require(result.TryAdd(key, pair.Value), $"{context} contains duplicate key '{key}'.");
        }
        if (exactKeys.Length > 0)
        {
            RequireSequence(result.Keys, exactKeys, $"{context} keys");
        }
        return result;
    }

    private static void RequireNoUnknown(Dictionary<string, YamlNode> map, string context, params string[] allowed)
    {
        var allowedSet = allowed.ToHashSet(StringComparer.Ordinal);
        var unknown = map.Keys.FirstOrDefault(key => !allowedSet.Contains(key));
        Require(unknown is null, $"{context} contains an unknown or unsafe key: {unknown}.");
        Require(map.ContainsKey("steps") || context.Contains("steps[", StringComparison.Ordinal), $"{context} is missing steps.");
    }

    private static YamlNode[] Nodes(YamlNode node, string context)
    {
        Require(node is YamlSequenceNode, $"{context} must be a sequence.");
        return ((YamlSequenceNode)node).Children.ToArray();
    }

    private static string[] Sequence(YamlNode node, string context) =>
        Nodes(node, context).Select(item => Scalar(item, context)).ToArray();

    private static string Scalar(YamlNode node, string context)
    {
        Require(node is YamlScalarNode scalar && scalar.Value is not null, $"{context} must be a non-null scalar.");
        return ((YamlScalarNode)node).Value!;
    }

    private static bool IsNull(YamlNode node) => node is YamlScalarNode scalar && string.IsNullOrEmpty(scalar.Value);
    private static string NormalizeRun(string value) => string.Join('\n', value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line => line.TrimEnd())).Trim();

    private static void RequireSequence<T>(IEnumerable<T> actual, IEnumerable<T> expected, string subject)
    {
        var actualArray = actual.ToArray();
        var expectedArray = expected.ToArray();
        Require(actualArray.SequenceEqual(expectedArray), $"Unexpected {subject}. Expected [{string.Join(", ", expectedArray)}], found [{string.Join(", ", actualArray)}].");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"dotnet test (tests/\S+\.csproj)", System.Text.RegularExpressions.RegexOptions.None, 1000)]
    private static partial System.Text.RegularExpressions.Regex DotnetTestProjectRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"dotnet test ""?tests/(Inquiry\.[^/\s""]+)/bin/Release/[^/\s""]+/\1\.dll""?", System.Text.RegularExpressions.RegexOptions.None, 1000)]
    private static partial System.Text.RegularExpressions.Regex DotnetTestAssemblyRegex();

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ReleaseVerificationException(message);
        }
    }
}
