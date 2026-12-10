using System.ComponentModel;
using System.Text.Json;
using Consysto.Nesting.Ipc;
using ModelContextProtocol.Server;
namespace Consysto.Nesting.Mcp;

/// <summary>MCP tools. Read tools answer from the live window; experiment tools
/// work on a private copy inside the window and can only put a proposal in
/// front of the operator — the layout changes solely after the operator presses
/// Apply in the window.</summary>
[McpServerToolType]
public sealed class NestingTools(NestingIpcClient client)
{
    [McpServerTool(Name="get_session"), Description(
        "Read the current Consysto Nesting session: revision id, sheet options, "+
        "parts, placements with stable ids, sheet summaries, validation result, "+
        "conflicts, evaluation and any proposal awaiting the operator's decision. "+
        "All lengths are millimetres. Read-only.")]
    public Task<string> GetSession()=>Execute(NestingOperations.Session);

    [McpServerTool(Name="get_geometry"), Description(
        "Read exact part contours sampled to polylines plus placement transforms. "+
        "Coordinates are part-local; apply each placement X, Y, angle and mirror. "+
        "Sampling is for inspection only, not for manufacturing. Read-only.")]
    public Task<string> GetGeometry(
        [Description("Optional part index to limit the result")] int? partIndex=null,
        [Description("Maximum chord deviation in millimetres, 0.001..20")] double toleranceMm=0.5,
        [Description("Point cap per contour, 8..20000")] int maxPointsPerContour=400)
        =>Execute(NestingOperations.Geometry,new{partIndex,toleranceMm,maxPointsPerContour});

    [McpServerTool(Name="get_conflicts"), Description(
        "List every geometry conflict of the live layout: overlap, gap below the "+
        "requested clearance, outside the usable sheet, unverifiable or invalid "+
        "options. Read-only.")]
    public Task<string> GetConflicts()=>Execute(NestingOperations.Conflicts);

    [McpServerTool(Name="get_history"), Description(
        "Read the operation journal: finished moves, rotations, mirrors, group "+
        "edits, imports, optimizer attempts, applied or rejected proposals and "+
        "undo, with revisions, metrics before and after, and acceptance. "+
        "Read-only.")]
    public Task<string> GetHistory(
        [Description("Newest entries to return, 1..2000")] int limit=50)
        =>Execute(NestingOperations.History,new{limit});

    [McpServerTool(Name="evaluate_layout"), Description(
        "Evaluate the current layout: sheets, material area, utilization, "+
        "occupied envelope, largest clean edge remnant, clear strips and total "+
        "cut length. Read-only.")]
    public Task<string> EvaluateLayout()=>Execute(NestingOperations.Evaluate);

    [McpServerTool(Name="experiment_create"), Description(
        "Create a private copy of the current layout for experiments. The live "+
        "layout keeps working as before. Copy lives 30 minutes; up to 8 copies "+
        "at once. Returns the copy with placement ids identical to the live ones.")]
    public Task<string> ExperimentCreate()
        =>Execute(NestingOperations.ExperimentCreate);

    [McpServerTool(Name="experiment_move"), Description(
        "Move placements inside a private experiment copy by a delta in mm. "+
        "Draft positions are allowed in the copy; the proposal will still be "+
        "validated before the operator sees it.")]
    public Task<string> ExperimentMove(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement ids from get_session or get_geometry")] string[] placementIds,
        [Description("Delta X in millimetres")] double dx,
        [Description("Delta Y in millimetres")] double dy)
        =>Execute(NestingOperations.ExperimentMove,Arguments(experimentId,placementIds,
            new{dx,dy}));

    [McpServerTool(Name="experiment_rotate"), Description(
        "Rotate placements inside a private experiment copy, degrees clockwise.")]
    public Task<string> ExperimentRotate(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement ids from get_session or get_geometry")] string[] placementIds,
        [Description("Rotation in degrees, clockwise positive")] double degrees,
        [Description("Rotate each placement around its own center instead of the group center")] bool individually=false)
        =>Execute(NestingOperations.ExperimentRotate,Arguments(experimentId,placementIds,
            new{degrees,individually}));

    [McpServerTool(Name="experiment_mirror"), Description(
        "Mirror placements inside a private experiment copy. Only allowed for "+
        "parts whose operator enabled mirroring.")]
    public Task<string> ExperimentMirror(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement ids from get_session or get_geometry")] string[] placementIds)
        =>Execute(NestingOperations.ExperimentMirror,Arguments(experimentId,placementIds,null));

    [McpServerTool(Name="experiment_set_placement"), Description(
        "Place one instance inside a private experiment copy: absolute X, Y in "+
        "millimetres, angle in degrees clockwise, optional mirror flag (only for "+
        "parts with mirroring enabled).")]
    public Task<string> ExperimentSetPlacement(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement id from get_session or get_geometry")] string placementId,
        [Description("Absolute X in millimetres")] double x,
        [Description("Absolute Y in millimetres")] double y,
        [Description("Rotation in degrees, clockwise positive")] double angle=0,
        [Description("Mirror the part; requires operator permission on this part")] bool mirrored=false)
        =>Execute(NestingOperations.ExperimentSet,new{experimentId,placementId,x,y,angle,mirrored});

    [McpServerTool(Name="experiment_evaluate"), Description(
        "Evaluate a private experiment copy: conflicts, validation, utilization, "+
        "cut length. Compare with evaluate_layout on the live layout.")]
    public Task<string> ExperimentEvaluate(
        [Description("Experiment id from experiment_create")] string experimentId)
        =>Execute(NestingOperations.ExperimentEvaluate,new{experimentId});

    [McpServerTool(Name="experiment_discard"), Description(
        "Delete a private experiment copy you no longer need.")]
    public Task<string> ExperimentDiscard(
        [Description("Experiment id from experiment_create")] string experimentId)
        =>Execute(NestingOperations.ExperimentDiscard,new{experimentId});

    [McpServerTool(Name="propose_experiment"), Description(
        "Submit a validated experiment to the operator. Requires the revision id "+
        "you based the experiment on; it must still match the live layout. The "+
        "proposal appears in the Consysto Nesting window and the layout changes "+
        "only after the operator presses Apply. You cannot apply it yourself.")]
    public Task<string> ProposeExperiment(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Revision id the experiment was computed on, from get_session")] string expectedRevision,
        [Description("Short note for the operator, what this proposal improves")] string? note=null)
        =>Execute(NestingOperations.ExperimentPropose,new{experimentId,expectedRevision,note});

    [McpServerTool(Name="set_mirror_permission"), Description(
        "Set the operator's mirror permission in part metadata. With all=true it "+
        "applies to every part. This changes what the optimizer and experiments "+
        "may mirror; it never moves a placement. The revision changes because "+
        "part metadata is part of it.")]
    public Task<string> SetMirrorPermission(
        [Description("Part index; omit when all=true")] int? partIndex=null,
        [Description("Apply to every part in the list")] bool all=false,
        [Description("true=allow mirroring, false=forbid")] bool allowed=true)
    {
        if(all&&partIndex!=null)
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                ok=false,operation="part-permission",
                error="Укажите либо all=true, либо partIndex."
            },NestingProtocol.Json));
        return Execute(NestingOperations.PartPermission,new{partIndex,all,allowed});
    }

    private static Dictionary<string,object?> Arguments(string experimentId,
        string[]? placementIds,object? extra)
    {
        var arguments=new Dictionary<string,object?>{["experimentId"]=experimentId};
        if(placementIds!=null)arguments["placementIds"]=placementIds;
        if(extra!=null)
            foreach(var property in extra.GetType().GetProperties())
                arguments[property.Name]=property.GetValue(extra);
        return arguments;
    }

    private async Task<string> Execute(string operation,object? arguments=null)
    {
        try
        {
            return await client.CallRawAsync(operation,arguments).ConfigureAwait(false);
        }
        catch(NestingIpcException ex)
        {
            // A business refusal from the application (stale revision, invalid
            // proposal, unknown id) is a normal answer, not an availability problem.
            return JsonSerializer.Serialize(new{ok=false,operation,error=ex.Message},
                NestingProtocol.Json);
        }
        catch(Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                ok=false,
                operation,
                error="Consysto Nesting недоступен: "+ex.Message,
                hint="Откройте Consysto Nesting и загрузите раскладку. "+
                    "Мост работает только с запущенным окном приложения.",
                pipe=client.PipeName
            },NestingProtocol.Json);
        }
    }
}
