using Amazon.CDK;
using Homebase.Infra;

var app = new App();

// cdk deploy -c prefix=homebase (the default). The prefix names the stack, its resources and the SSM folder.
var prefix = app.Node.TryGetContext("prefix") as string ?? "homebase";

new HomebaseStack(app, $"{char.ToUpperInvariant(prefix[0])}{prefix[1..]}Stack", new HomebaseStackProps
{
    Prefix = prefix,
    RepoRoot = HomebaseStack.FindRepoRoot(),
    Env = new Amazon.CDK.Environment
    {
        Account = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_ACCOUNT"),
        Region = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_REGION"),
    },
});

app.Synth();
