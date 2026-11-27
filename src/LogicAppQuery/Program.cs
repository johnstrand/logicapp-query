using System.CommandLine;
using LogicAppQuery;

var root = CliBuilder.BuildRootCommand();
return await root.Parse(args, new ParserConfiguration()).InvokeAsync(new InvocationConfiguration(), CancellationToken.None);
