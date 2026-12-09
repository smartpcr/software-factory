// -----------------------------------------------------------------------
// <copyright file="PlanRevisionEndpoints.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Endpoints;

using Forge.Api.Auth;
using Forge.Api.Services.Stories;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// <c>GET /api/stories/{storyId}/spawn/plan-revision</c> lists the workstreams that an
/// operator's revision of <c>implementation-plan.md</c> on the base branch affects;
/// <c>POST</c> applies the operator's picks (<see cref="PlanRevisionService"/>).
/// </summary>
internal static class PlanRevisionEndpoints
{
    public static async Task<IResult> PreviewAsync(
        HttpContext ctx, string storyId, PlanRevisionService service)
    {
        try
        {
            return Results.Ok(await service.PreviewAsync(storyId, ctx.RequestAborted));
        }
        catch (PlanRevisionService.PlanRevisionException ex)
        {
            return Results.Problem(title: ex.Message, statusCode: ex.Status);
        }
    }

    public static async Task<IResult> ApplyAsync(
        HttpContext ctx,
        string storyId,
        [FromBody] PlanRevisionService.ApplyRequest request,
        PlanRevisionService service,
        ForgeActionContext action)
    {
        var auth = ForgeUser.RequireWriter(ctx);
        if (auth is not null) return auth;
        if (request is null || string.IsNullOrEmpty(request.PlanHash))
        {
            return Results.Problem(title: "planHash is required: apply the list you reviewed.", statusCode: 400);
        }

        var actor = (await action.ActorAsync(ctx.RequestAborted))?.UserId ?? "operator";
        try
        {
            return Results.Ok(await service.ApplyAsync(storyId, request, actor, ctx.RequestAborted));
        }
        catch (PlanRevisionService.PlanRevisionException ex)
        {
            return Results.Problem(title: ex.Message, statusCode: ex.Status);
        }
    }
}
