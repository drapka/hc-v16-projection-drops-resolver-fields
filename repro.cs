// Repro: HotChocolate v16 REGRESSION — queryable projection stops projecting fields whose
// resolver is declared on a different type than the entity (e.g. [ExtendObjectType] resolver
// classes). Works in 15.1.9, breaks in 16.3.0.
//
// v16 added QueryableProjectionHandlerBase.CanProjectMember (did NOT exist in v15):
//   var resolverMember = selection.Field.ResolverMember;
//   if (resolverMember is null) return true;
//   if (resolverMember.ReflectedType == selection.Field.DeclaringType.RuntimeType) return true;
//   return resolverMember.IsDefined(typeof(BindMemberAttribute), inherit: true);   // else: NOT projected
// The scalar/list handlers now gate CanHandle on CanProjectMember, so a type-extension resolver
// field (ResolverMember.ReflectedType = the extension class, not the entity) is SKIPPED from the
// projection in v16 but was projected in v15.
//
// Two consequences, both shown below (`name` is resolved by ChildResolvers, a separate type):
//
//   1. SILENT DATA LOSS (CONTROL query, `children { id name }`):
//      v15 -> name = "a"      (property projected, resolver reads materialized value)
//      v16 -> name = ""       (property NOT projected; [Parent] resolver reads a default entity)
//
//   2. CRASH (FAILING query, `children { name }` — the extension field is the ONLY child selection):
//      v15 -> returns data
//      v16 -> "Unexpected Execution Error":
//             System.ArgumentException: Property 'Int32 Id' is not defined for type
//             'System.Collections.Generic.List`1[Child]' (Parameter 'property')
//      Because the child projection is now empty, QueryableProjectionListHandler leaks its pushed
//      instance (OnBeforeEnter pushes; the empty-projection early-return in TryHandleLeave skips
//      PopInstance), so the trailing sibling `id` binds against the leaked List<Child>. That leak
//      is a separate, older defect that v16's CanProjectMember change now routes real schemas into.
//
// Verified: CONTROL name="a" / FAILING ok on 15.1.9; CONTROL name="" / FAILING crash on 16.3.0.
//
// Run: dotnet run repro.cs      (swap the #:package versions to 15.1.9 to see it pass there)

#:package HotChocolate.AspNetCore@16.3.0
#:package HotChocolate.Data@16.3.0

using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

var executor = await new ServiceCollection()
    .AddGraphQLServer()
    .AddQueryType<Query>()
    .AddTypeExtension<ChildResolvers>()
    .AddProjections()
    .ModifyRequestOptions(o => o.IncludeExceptionDetails = true) // surface the underlying ArgumentException
    .Services
    .BuildServiceProvider()
    .GetRequestExecutorAsync();

await Run(
    "CONTROL  — children { id name }: v15 name=\"a\"; v16 name=\"\" (silent data loss, no error)",
    "{ parents { children { id name } id } }");

await Run(
    "FAILING  — children { name } only: v15 returns data; v16 crashes (empty projection -> leak)",
    "{ parents { children { name } id } }");

async Task Run(string label, string query)
{
    Console.WriteLine($"--- {label}");
    Console.WriteLine($"    query:  {query}");
    await using var result = await executor.ExecuteAsync(query);
    Console.WriteLine($"    result: {result.ToJson(withIndentations: false)}\n");
}

public sealed class Query
{
    [UseProjection]
    public IQueryable<Parent> GetParents() =>
        new List<Parent>
        {
            new() { Id = 1, Children = [new Child { Id = 10, Name = "a" }, new Child { Id = 11, Name = "b" }] }
        }.AsQueryable();
}

public sealed class Parent
{
    public int Id { get; set; }
    public List<Child> Children { get; set; } = [];
}

public sealed class Child
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

// Resolver for `name` declared on a DIFFERENT type than Child. In v16 CanProjectMember skips it
// (ResolverMember.ReflectedType == ChildResolvers != Child) unless [BindMember]; v15 projected it.
[ExtendObjectType(typeof(Child))]
public sealed class ChildResolvers
{
    public string Name([Parent] Child c) => c.Name;
}
