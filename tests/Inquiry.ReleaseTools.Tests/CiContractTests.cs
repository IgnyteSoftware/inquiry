using System.Text.Json.Nodes;

namespace Inquiry.ReleaseTools.Tests;

public sealed class CiContractTests
{
    [Fact]
    public void Repository_CI_matches_versioned_contract()
    {
        CiContractVerifier.Verify(
            RepositoryFixture.Root,
            Path.Combine(RepositoryFixture.Root, "eng", "ci-required-v1.json"),
            Path.Combine(RepositoryFixture.Root, ".github", "workflows", "ci.yml"));
    }

    [Fact]
    public void Release_workflow_publishes_only_from_immutable_release_tags_on_main()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryFixture.Root, ".github", "workflows", "release.yml"));

        // Publishing is tag-driven: v* tags are creation-restricted and immutable via the
        // protect-release-tags ruleset, the tagged commit must be reachable from main, and the
        // bundle is packed and verified from that exact commit — never from mutable branch state.
        Assert.Contains("tags: ['v*']", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("branches:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("workflow_dispatch", workflow, StringComparison.Ordinal);
        Assert.Contains("uses: ./.github/workflows/scheduled.yml", workflow, StringComparison.Ordinal);
        Assert.Contains("needs: [correctness, integration, security]", workflow, StringComparison.Ordinal);
        Assert.Contains("RELEASE_INTEGRATION_RESULT: ${{ needs.integration.result }}", workflow, StringComparison.Ordinal);
        Assert.Contains("merge-base --is-ancestor", workflow, StringComparison.Ordinal);
        Assert.Contains("./eng/pack-release.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("--skip-duplicate", workflow, StringComparison.Ordinal);
        Assert.Contains("environment: nuget-release", workflow, StringComparison.Ordinal);

        // Release notes: the curated CHANGELOG section is the body, extracted by
        // scripts/release-notes.sh (fail-closed when the section is missing or empty, or
        // when Unreleased still has entries at the newest release) in a step that does not
        // hold GH_TOKEN, and the tag ref is read from the environment, never interpolated
        // into the script.
        Assert.Contains("--notes-file", workflow, StringComparison.Ordinal);
        Assert.Contains("scripts/release-notes.sh \"$TAG\" > \"$RUNNER_TEMP/release-notes.md\"", workflow, StringComparison.Ordinal);
        var extractStep = workflow.IndexOf("Extract release notes", StringComparison.Ordinal);
        var tokenUse = workflow.IndexOf("GH_TOKEN", StringComparison.Ordinal);
        Assert.True(extractStep >= 0 && (tokenUse < 0 || extractStep < tokenUse),
            "The release-notes extraction step must run before (and without) GH_TOKEN.");
        Assert.Contains("$ref = $env:GITHUB_REF", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("$ref = '${{", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Unexpected_contract_matrix_or_job_drift_is_rejected()
    {
        var contract = JsonNode.Parse(File.ReadAllText(
            Path.Combine(RepositoryFixture.Root, "eng", "ci-required-v1.json")))!.AsObject();
        var buildJob = contract["requiredJobs"]!.AsArray()
            .Select(job => job!.AsObject())
            .Single(job => job["job"]!.GetValue<string>() == "build-and-unit");
        buildJob["matrix"] = new JsonObject { ["unexpected"] = new JsonArray("value") };

        var path = Path.Combine(Path.GetTempPath(), $"inquiry-ci-contract-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, contract.ToJsonString());
        try
        {
            var exception = Assert.Throws<ReleaseVerificationException>(() => CiContractVerifier.Verify(
                RepositoryFixture.Root,
                path,
                Path.Combine(RepositoryFixture.Root, ".github", "workflows", "ci.yml")));
            Assert.Contains("hidden integration matrices", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("bash -c 'exit 0' {0}")]
    [InlineData("!unsafe pwsh")]
    [InlineData("\"pwsh\"")]
    [InlineData("&approved-shell pwsh\n        shell-copy: *approved-shell")]
    public void Run_step_shell_drift_is_rejected(string shell)
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryFixture.Root, ".github", "workflows", "ci.yml"));
        const string approvedShell = "        shell: pwsh";
        Assert.Contains(approvedShell, workflow, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"inquiry-ci-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, workflow.Replace(approvedShell, $"        shell: {shell}", StringComparison.Ordinal));
        try
        {
            Assert.Throws<ReleaseVerificationException>(() => CiContractVerifier.Verify(
                RepositoryFixture.Root,
                Path.Combine(RepositoryFixture.Root, "eng", "ci-required-v1.json"),
                path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("if: always()", "if: success()")]
    [InlineData("branches: [main]", "branches: [main, prerelease]")]
    [InlineData("fail: true", "fail: \"true\"")]
    [InlineData("name: CI", "name: &workflow-name CI")]
    [InlineData("actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9", "actions/upload-artifact@v7")]
    [InlineData("if-no-files-found: error", "if-no-files-found: warn")]
    [InlineData("name: CI", "name: CI\nname: CI")]
    [InlineData("      - run: dotnet restore Inquiry.slnx", "      - run: dotnet restore Inquiry.slnx\n        continue-on-error: true")]
    [InlineData("      - run: dotnet restore Inquiry.slnx", "      - if: success()\n        run: dotnet restore Inquiry.slnx")]
    [InlineData("      - run: dotnet restore Inquiry.slnx", "      - shell: bash -c 'exit 0' {0}\n        run: dotnet restore Inquiry.slnx")]
    [InlineData("        shell: pwsh\n        run: ./eng/pack-release.ps1", "        run: ./eng/pack-release.ps1")]
    [InlineData("dotnet restore", "dotnet restore && echo bypass")]
    [InlineData("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", "evil/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1")]
    [InlineData("      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7\n      - uses: actions/setup-dotnet", "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7\n        with:\n          repository: attacker/repository\n          ref: main\n          path: poisoned\n      - uses: actions/setup-dotnet")]
    [InlineData("          fetch-depth: 0", "          fetch-depth: 0\n          ref: prerelease")]
    [InlineData("          dotnet-version: 10.0.x", "          dotnet-version: 10.0.x\n          source-url: https://attacker.invalid/feed")]
    [InlineData("          ARTIFACT_DIGEST: ${{ steps.upload.outputs.artifact-digest }}", "          ARTIFACT_DIGEST: ${{ steps.upload.outputs.artifact-digest }}\n          UNAPPROVED: bypass")]
    [InlineData("  ci-required-v1:", "  unexpected-job:\n    runs-on: ubuntu-latest\n    steps:\n      - run: true\n\n  ci-required-v1:")]
    [InlineData("    if: vars.ENABLE_ATTESTATIONS == 'true' && (github.event_name != 'pull_request' || github.event.pull_request.head.repo.full_name == github.repository)", "    if: vars.ENABLE_ATTESTATIONS == 'true'")]
    [InlineData("    permissions:\n      contents: read\n    outputs:", "    permissions:\n      contents: read\n      id-token: write\n    outputs:")]
    [InlineData("      - name: Download the producer artifact by immutable ID\n        uses: actions/download-artifact@9000827ccba6bdab643e8b6fd33ac0654aef8333 # v8\n        with:\n          artifact-ids: ${{ needs.package-producer.outputs.artifact-id }}\n          path: .artifacts/downloaded\n          merge-multiple: true\n      - name: Attest", "      - name: Download the producer artifact by immutable ID\n        uses: actions/download-artifact@9000827ccba6bdab643e8b6fd33ac0654aef8333 # v8\n        with:\n          artifact-ids: ${{ needs.package-producer.outputs.artifact-id }}\n          path: .artifacts/downloaded\n          merge-multiple: true\n      - run: ./build.sh\n      - name: Attest")]
    [InlineData("docfx docs/site/docfx.json --warningsAsErrors", "docfx docs/site/docfx.json")]
    [InlineData("    needs: [build-and-unit, aot-smoke, package-producer, package-verifier, docs]", "    needs: [build-and-unit, aot-smoke, package-producer, package-verifier]")]
    public void Contract_drift_is_rejected(string oldValue, string newValue)
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryFixture.Root, ".github", "workflows", "ci.yml"))
            .ReplaceLineEndings("\n");
        Assert.Contains(oldValue, workflow, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"inquiry-ci-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, workflow.Replace(oldValue, newValue, StringComparison.Ordinal));
        try
        {
            Assert.Throws<ReleaseVerificationException>(() => CiContractVerifier.Verify(
                RepositoryFixture.Root,
                Path.Combine(RepositoryFixture.Root, "eng", "ci-required-v1.json"),
                path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("cron: '0 6 * * *'", "cron: '0 6 * * 1'")]
    [InlineData("provider: [PostgreSql, MySql, MariaDb, SqlServer, Oracle]", "provider: [PostgreSql, MySql, MariaDb, SqlServer]")]
    [InlineData("dotnet test tests/Inquiry.${{ matrix.provider }}.Tests/Inquiry.${{ matrix.provider }}.Tests.csproj -c Release -f net11.0 --no-build --logger \"trx;LogFileName=${{ matrix.provider }}-net11.0.trx\" --results-directory test-results || status=1", "dotnet test tests/Inquiry.${{ matrix.provider }}.Tests/Inquiry.${{ matrix.provider }}.Tests.csproj -c Release -f net10.0 --no-build --logger \"trx;LogFileName=${{ matrix.provider }}-net10.0.trx\" --results-directory test-results || status=1")]
    [InlineData("      - name: Integration tests (${{ matrix.provider }} on net10.0 and net11.0)", "      - name: Integration tests (${{ matrix.provider }} on net10.0 and net11.0)\n        continue-on-error: true")]
    [InlineData("          INQUIRY_SQLSERVER_IMAGE: ${{ matrix.provider == 'SqlServer' && 'inquiry-sqlserver-fts:2022-cu14' || '' }}", "          INQUIRY_SQLSERVER_IMAGE: ${{ matrix.provider == 'SqlServer' && 'inquiry-sqlserver-fts:2022-cu14' || '' }}\n          INQUIRY_REQUIRE_DOCKER: 0")]
    [InlineData("      TESTCONTAINERS_RYUK_DISABLED: \"true\"", "      TESTCONTAINERS_RYUK_DISABLED: \"false\"")]
    [InlineData("      - name: Preflight SQL Server image runtime user\n        if: matrix.provider == 'SqlServer'", "      - name: Preflight SQL Server image runtime user")]
    [InlineData("      - name: Integration tests (${{ matrix.provider }} on net10.0 and net11.0)\n        env:\n          INQUIRY_SQLSERVER_IMAGE: ${{ matrix.provider == 'SqlServer' && 'inquiry-sqlserver-fts:2022-cu14' || '' }}", "      - name: Renamed integration step")]
    public void Scheduled_integration_contract_drift_is_rejected(string oldValue, string newValue)
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryFixture.Root, ".github", "workflows", "scheduled.yml"))
            .ReplaceLineEndings("\n");
        Assert.Contains(oldValue, workflow, StringComparison.Ordinal);
        var path = Path.Combine(Path.GetTempPath(), $"inquiry-scheduled-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, workflow.Replace(oldValue, newValue, StringComparison.Ordinal));
        try
        {
            Assert.Throws<ReleaseVerificationException>(() => CiContractVerifier.Verify(
                RepositoryFixture.Root,
                Path.Combine(RepositoryFixture.Root, "eng", "ci-required-v1.json"),
                Path.Combine(RepositoryFixture.Root, ".github", "workflows", "ci.yml"),
                path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
