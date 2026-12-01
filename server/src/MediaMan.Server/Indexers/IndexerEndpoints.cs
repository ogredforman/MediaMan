using MediaMan.Core;
using MediaMan.Indexers.Definitions;
using MediaMan.Server.Endpoints;
using MediaMan.Server.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MediaMan.Server.Indexers;

/// <summary>The contract's <c>ImportDefinitionsRequest</c>.</summary>
public sealed record ImportDefinitionsRequest(string? Url = null);

/// <summary>Definition import and indexer management (SPEC §8 indexers [M]); all need <c>indexers.manage</c>.</summary>
public static class IndexerEndpoints
{
    public static IEndpointRouteBuilder MapIndexerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/indexer-definitions", async (IndexerDefinitionService definitions, CancellationToken ct) =>
                TypedResults.Ok(new { items = await definitions.ListAsync(ct) }))
            .RequiresPermission(Permissions.IndexersManage);
        app.MapPost("/indexer-definitions/import", ImportAsync).RequiresPermission(Permissions.IndexersManage);
        app.MapGet("/indexers", async (IndexerService indexers, CancellationToken ct) =>
                TypedResults.Ok(new { items = await indexers.ListAsync(ct) }))
            .RequiresPermission(Permissions.IndexersManage);
        app.MapPost("/indexers", CreateAsync).RequiresPermission(Permissions.IndexersManage);
        app.MapGet("/indexers/{indexerId}", async Task<Results<Ok<IndexerDto>, ProblemHttpResult>> (
                Guid indexerId, IndexerService indexers, CancellationToken ct) =>
                await indexers.GetAsync(indexerId, ct) is { } indexer ? TypedResults.Ok(indexer) : NotFound())
            .RequiresPermission(Permissions.IndexersManage);
        app.MapPatch("/indexers/{indexerId}", UpdateAsync).RequiresPermission(Permissions.IndexersManage);
        app.MapPost("/indexers/{indexerId}/test", async Task<Results<Ok<IndexerDto>, ProblemHttpResult>> (
                Guid indexerId, IndexerService indexers, CancellationToken ct) =>
                await indexers.TestAsync(indexerId, ct) is { } indexer ? TypedResults.Ok(indexer) : NotFound())
            .RequiresPermission(Permissions.IndexersManage);
        app.MapDelete("/indexers/{indexerId}", async Task<Results<NoContent, ProblemHttpResult>> (
                Guid indexerId, IndexerService indexers, CancellationToken ct) =>
                await indexers.DeleteAsync(indexerId, ct) ? TypedResults.NoContent() : NotFound())
            .RequiresPermission(Permissions.IndexersManage);
        return app;
    }

    private static async Task<Results<Ok<DefinitionImportResult>, ValidationProblem, ProblemHttpResult>> ImportAsync(
        ImportDefinitionsRequest request, IndexerDefinitionService definitions, CancellationToken ct)
    {
        // Any http(s) address is accepted, internal ones too, for indexers.manage holders: the body is only parsed as a zip
        // or YAML, a failed download reports its status alone, and a page that isn't a definition is skipped with a parse error.
        Uri url;
        if (string.IsNullOrWhiteSpace(request.Url))
        {
            url = HttpDefinitionSource.DefaultUrl;
        }
        else if (!Uri.TryCreate(request.Url.Trim(), UriKind.Absolute, out url!) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["url"] = ["Give a full http or https address, or leave it empty for the community definitions."] },
                "The definitions URL can't be used.", title: "Check the definitions URL.",
                extensions: new Dictionary<string, object?>
                {
                    [Problems.CodeKey] = "bad_request",
                    [Problems.ActionKey] = "Paste the full address of a definitions zip or .yml file, then import.",
                });
        }

        try
        {
            return TypedResults.Ok(await definitions.ImportAsync(url, ct));
        }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException
                                      || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // InvalidDataException: a corrupt zip; TaskCanceledException without our token: the download timed out.
            return Problems.Result(StatusCodes.Status502BadGateway, "indexers.source_unavailable", "Definitions couldn't be downloaded.",
                $"Downloading definitions from {url} failed: {e.Message}",
                "Check the address and your internet connection, then import again.");
        }
    }

    private static async Task<Results<Created<IndexerDto>, ValidationProblem>> CreateAsync(
        IndexerCreateRequest request, IndexerService indexers, CancellationToken ct)
    {
        var outcome = await indexers.CreateAsync(request, ct);
        return outcome.Indexer is { } indexer ? TypedResults.Created($"/indexers/{indexer.Id}", indexer) : Invalid(outcome.Errors!);
    }

    private static async Task<Results<Ok<IndexerDto>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid indexerId, IndexerUpdateRequest request, IndexerService indexers, CancellationToken ct)
    {
        var outcome = await indexers.UpdateAsync(indexerId, request, ct);
        return outcome switch
        {
            { Indexer: { } indexer } => TypedResults.Ok(indexer),
            { Errors: { } errors } => Invalid(errors),
            _ => NotFound(),
        };
    }

    private static ValidationProblem Invalid(Dictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, "Some indexer settings are invalid.", title: "Check the indexer.",
            extensions: new Dictionary<string, object?>
            {
                [Problems.CodeKey] = "indexers.invalid",
                [Problems.ActionKey] = "Fix the highlighted fields, then save.",
            });

    private static ProblemHttpResult NotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, "indexers.not_found", "Indexer not found.",
            "No indexer has that id; it may have been removed.", "Go back to the indexer list and refresh it.");
}
