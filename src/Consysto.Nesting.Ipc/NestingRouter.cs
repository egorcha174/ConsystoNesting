using System.Text.Json;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Ipc;

/// <summary>Maps bridge operations to workspace calls. It contains no state and
/// no UI logic: the same router serves the desktop window and the tests, so an
/// agent cannot get a different answer from a different host.</summary>
public sealed class NestingRouter
{
    private readonly string app;
    private readonly string version;
    private readonly Func<string?>? licenseGuard;

    public NestingRouter(LayoutWorkspace workspace,string app,string version,Func<string?>? licenseGuard=null)
    {
        Workspace=workspace;
        this.app=app;
        this.version=version;
        this.licenseGuard=licenseGuard;
    }

    public LayoutWorkspace Workspace { get; }

    public object? Execute(string operation,JsonElement? arguments)
    {
        switch(operation)
        {
            case NestingOperations.Session:
                return LayoutSnapshot.Session(Workspace.Session,app,version,
                    Environment.ProcessId,Workspace.Pending);
            case NestingOperations.Geometry:
                return LayoutSnapshot.Geometry(Workspace.Session,Int(arguments,"partIndex"),
                    Number(arguments,"toleranceMm",0.5),
                    Int(arguments,"maxPointsPerContour")??400);
            case NestingOperations.Conflicts:
                return Workspace.Session.Layout==null
                    ?Array.Empty<ConflictDto>()
                    :LayoutSafety.InspectDetails(Workspace.Session.Layout)
                        .Select(c=>new ConflictDto(c.Kind,c.SheetIndex,c.IndexA,c.IndexB,
                            c.PartA,c.PartB,c.Reason)).ToArray();
            case NestingOperations.History:
                return LayoutSnapshot.History(Workspace.Session,
                    Int(arguments,"limit")??50);
            case NestingOperations.Evaluate:
                return LayoutSnapshot.Evaluate(Workspace.Session);
            case NestingOperations.ExperimentCreate:
                RequireLicense();
                return LayoutSnapshot.Experiment(Workspace.CreateExperiment());
            case NestingOperations.ExperimentEvaluate:
                return LayoutSnapshot.Experiment(Required(arguments));
            case NestingOperations.ExperimentMove:
            {
                RequireLicense();
                var experiment=Required(arguments);
                Apply(experiment.Move(Ids(arguments),Number(arguments,"dx",0),
                    Number(arguments,"dy",0)));
                return LayoutSnapshot.Experiment(experiment);
            }
            case NestingOperations.ExperimentRotate:
            {
                RequireLicense();
                var experiment=Required(arguments);
                Apply(experiment.Rotate(Ids(arguments),Number(arguments,"degrees",0),
                    Bool(arguments,"individually")));
                return LayoutSnapshot.Experiment(experiment);
            }
            case NestingOperations.ExperimentMirror:
            {
                RequireLicense();
                var experiment=Required(arguments);
                Apply(experiment.Mirror(Ids(arguments)));
                return LayoutSnapshot.Experiment(experiment);
            }
            case NestingOperations.ExperimentSet:
            {
                RequireLicense();
                var experiment=Required(arguments);
                var id=GuidArgument(arguments,"placementId");
                Apply(experiment.SetPlacement(id,Number(arguments,"x",double.NaN),
                    Number(arguments,"y",double.NaN),Number(arguments,"angle",0),
                    Bool(arguments,"mirrored")));
                return LayoutSnapshot.Experiment(experiment);
            }
            case NestingOperations.ExperimentDiscard:
            {
                var id=GuidArgument(arguments,"experimentId");
                if(!Workspace.DiscardExperiment(id))
                    throw new NestingIpcException("Эксперимент не найден.");
                return new {ok=true};
            }
            case NestingOperations.PartPermission:
            {
                RequireLicense();
                bool allowed=Bool(arguments,"allowed");
                int changed=Bool(arguments,"all")
                    ?Workspace.Session.SetMirrorPermissionAll(allowed)
                    :Workspace.Session.SetMirrorPermission(
                        Int(arguments,"partIndex")
                        ??throw new NestingIpcException("Не указан partIndex."),
                        allowed);
                return new{ok=true,changedParts=changed,
                    revision=Workspace.Session.RevisionId};
            }
            case NestingOperations.ExperimentPropose:
            {
                RequireLicense();
                var id=GuidArgument(arguments,"experimentId");
                var expected=Text(arguments,"expectedRevision")
                    ??throw new NestingIpcException(
                        "Не указана ревизия, на которой посчитан эксперимент.");
                Apply(Workspace.Propose(id,expected,Text(arguments,"note")));
                return new
                {
                    status="pending-operator-confirmation",
                    message="Предложение показано оператору в окне Consysto Nesting. "+
                        "Раскладка изменится только после нажатия «Применить».",
                    proposal=Workspace.Pending==null?null:
                        LayoutSnapshot.Proposal(Workspace.Pending)
                };
            }
            default:
                throw new NestingIpcException(
                    "Неизвестная операция моста нестинга: "+operation);
        }
    }

    private void RequireLicense()
    {
        var err=licenseGuard?.Invoke();
        if(!string.IsNullOrEmpty(err))
            throw new NestingIpcException(err);
    }

    private LayoutExperiment Required(JsonElement? arguments)
    {
        var id=GuidArgument(arguments,"experimentId");
        return Workspace.Find(id)??throw new NestingIpcException(
            "Эксперимент не найден или устарел. Создайте новый.");
    }

    private static void Apply(LayoutCommandResult result)
    {
        if(!result.Ok)throw new NestingIpcException(result.Reason);
    }

    private static string? Text(JsonElement? arguments,string name)
    {
        if(arguments is not { } value||value.ValueKind!=JsonValueKind.Object)return null;
        if(!value.TryGetProperty(name,out var property)||
           property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return null;
        return property.ValueKind==JsonValueKind.String?property.GetString():null;
    }

    private static int? Int(JsonElement? arguments,string name)
    {
        if(arguments is not { } value||value.ValueKind!=JsonValueKind.Object)return null;
        if(!value.TryGetProperty(name,out var property)||
           property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return null;
        return property.TryGetInt32(out int number)?number:null;
    }

    private static double Number(JsonElement? arguments,string name,double fallback)
    {
        if(arguments is not { } value||value.ValueKind!=JsonValueKind.Object)return fallback;
        if(!value.TryGetProperty(name,out var property)||
           property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return fallback;
        return property.TryGetDouble(out double number)&&double.IsFinite(number)
            ?number:fallback;
    }

    private static bool Bool(JsonElement? arguments,string name)
    {
        if(arguments is not { } value||value.ValueKind!=JsonValueKind.Object)return false;
        return value.TryGetProperty(name,out var property)&&
            property.ValueKind==JsonValueKind.True;
    }

    private static Guid GuidArgument(JsonElement? arguments,string name)
    {
        var text=Text(arguments,name)??throw new NestingIpcException(
            "Не указан идентификатор "+name+".");
        return ParseGuid(text,name);
    }

    private static Guid[] Ids(JsonElement? arguments)
    {
        if(arguments is not { } value||value.ValueKind!=JsonValueKind.Object||
           !value.TryGetProperty("placementIds",out var property)||
           property.ValueKind!=JsonValueKind.Array)
            throw new NestingIpcException("Не указаны идентификаторы размещений.");
        var ids=new List<Guid>();
        foreach(var item in property.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.String)
                throw new NestingIpcException(
                    "Идентификатор размещения должен быть строкой.");
            ids.Add(ParseGuid(item.GetString()??"","placementIds"));
        }
        if(ids.Count==0)
            throw new NestingIpcException("Не указаны идентификаторы размещений.");
        return ids.ToArray();
    }

    private static Guid ParseGuid(string text,string name)=>
        Guid.TryParse(text,out var id)&&id!=Guid.Empty?id:
            throw new NestingIpcException(
                $"Некорректный идентификатор в поле {name}: {text}");
}
