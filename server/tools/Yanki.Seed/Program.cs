// yanki-seed (m2-loadtools owns this project). Wave-0 skeleton: the project, its references and the
// shared token derivation exist so the package can start inside server/tools/** only.
using Yanki.Tools.Shared;

Console.Error.WriteLine(
    $"yanki-seed is not implemented yet. It will need {LoadSessionTokens.SecretVariable} (at least " +
    $"{LoadSessionTokens.MinimumSecretLength} characters) and a database it marked itself.");
return 2;
