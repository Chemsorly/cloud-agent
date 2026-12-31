// These tests start a Kubernetes cluster in a container.
// Without Docker: dotnet test --filter Category!=E2E. For the whole project, so a new test is covered too.
[assembly: AssemblyTrait("Category", "E2E")]
