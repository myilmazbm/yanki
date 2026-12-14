using System.Runtime.CompilerServices;

// The project file is shared (frozen); the test projects reach the package's internals through these attributes.
[assembly: InternalsVisibleTo("Yanki.UnitTests")]
[assembly: InternalsVisibleTo("Yanki.IntegrationTests")]
[assembly: InternalsVisibleTo("Yanki.ContractTests")]
