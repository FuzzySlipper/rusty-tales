using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The built-in generator steps, registered like any domain's steps.</summary>
internal sealed class GenerationDomain : ITalesDomain
{
    public string Id => "generation";

    public string Description => "The built-in generator layer steps: fill, noise, cellular, regions, rooms, connect, stamp, scatter, place and wfc.";

    public void Register(DomainRegistration domain)
    {
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Fill, GenSteps.Fill));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Noise, GenSteps.Noise));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Cellular, GenSteps.Cellular));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Regions, GenSteps.Regions));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Rooms, GenSteps.Rooms));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Connect, GenSteps.Connect));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Stamp, GenSteps.Stamp));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Scatter, GenSteps.Scatter));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Place, GenSteps.Place));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Wfc, GenSteps.Wfc));
    }
}
