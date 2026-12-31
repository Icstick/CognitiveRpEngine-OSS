namespace CognitiveRp.Workbench.Endpoints;

public interface IEndpointModule
{
    string Name => GetType().Name;
    string? ClientScriptPath => null;
    void MapEndpoints(IEndpointRouteBuilder routes);
}
