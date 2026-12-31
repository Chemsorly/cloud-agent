// These tests start Postgres, browsers and a login server in containers.
// Without Docker: dotnet test --filter Category!=E2E. For the whole project, so a new test is covered too.
[assembly: AssemblyTrait("Category", "E2E")]
