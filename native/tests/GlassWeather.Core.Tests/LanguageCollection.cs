using Xunit;

namespace GlassWeather.Core.Tests;

// Tests that switch the interface language (Tr.Use) change process-wide state. They run in this collection, which xUnit
// runs on its own after the parallel ones, so no other test (alerts pick their CAP language from it) sees a switched
// language half-way.
[CollectionDefinition("Tr", DisableParallelization = true)]
public sealed class LanguageCollection;
