# Architecture Profile

Generated: 2026-12-02

## Detected Patterns

### Layered / N-Tier — Medium confidence

Evidence:

- `src/GhPrApi/` is split by technical role: `Models/` (report shape and
  normalized vocabulary), `Options/` (configuration), `GitHub/` (upstream data
  access), `Caching/` (durable cache tier and TTL policy), `Services/` (report
  assembly, normalization, detection, formatting), `OpenApi/` (OpenAPI document
  transformers). `Program.cs` is the composition root and hosts the HTTP
  endpoints.
- Imports flow one way. `Models/` imports nothing from the project. `Options/`
  imports nothing. `GitHub/` imports only `GhPrApi.Options`. `Caching/` imports
  only `GhPrApi.Models`. `Services/` imports `Caching`, `GitHub`, `Models` and
  `Options`. `OpenApi/` imports nothing from the project. `Program.cs` imports
  all of them. No folder imports `Services/`, `OpenApi/` or `Program.cs`.
- No layer below `Program.cs` references ASP.NET Core endpoint types (`IResult`,
  `Results`, `HttpContext`). The formatters return strings, and `Program.cs`
  wraps them in responses. `OpenApi/` uses only the OpenAPI generator's types,
  and `Program.cs` attaches it to routes.

### Gateway behind an interface (Repository-like) — Low confidence

Evidence:

- `GitHub/IGitHubGraphQlClient.cs` is the only interface in the project. Its
  single production implementation, `GitHubGraphQlClient`, is the only type that
  talks to GitHub. `PullRequestReportService` depends on the interface, and the
  tests substitute fakes through it (`FakeGitHubGraphQlClient` in
  `PullRequestReportServiceTests` and `EndpointTests`).
- It is a gateway to a remote API rather than a repository over persistence, and
  there is no `ports/`/`adapters/` naming. That is not enough signal for
  Hexagonal.

### Pipe and Filter — Low confidence

Evidence:

- A report is computed as a fixed sequence: fetch the listing
  (`GitHubGraphQlClient`), fan out per-PR status (`PullRequestReportService`),
  normalize and classify each PR (`ReviewNormalizer`, `CiNormalizer`,
  `BranchNormalizer`, `RobotDetector`, `DependencyNameDetector`,
  `SecurityDetector`), assemble groups (`PullRequestReportBuilder`), then render
  (`HtmlReportFormatter`, `MarkdownReportFormatter`).
- The stages are plain method calls wired by constructor injection, with no
  `pipeline/`, `filters/` or stage abstraction. That is why this is Low.

## Detected Combination

No canonical combination. Custom hybrid: a small layered web service (Layered +
a gateway interface over the upstream API). No catalogued pattern other than
Layered reaches Medium confidence.

## Inferred Structural Rules

- `Models/` and `Options/` depend on nothing else in the project.
- `GitHub/` (upstream access) must not depend on `Services/`, `Caching/` or
  `Program.cs`. It sees configuration only through
  `IOptionsMonitor<GitHubOptions>`.
- `Caching/` must not depend on `GitHub/` or `Services/`.
- `Services/` must not depend on ASP.NET Core endpoint or HTTP types. Status
  codes, content types and `Results.*` stay in `Program.cs`.
- GitHub is reached only through `IGitHubGraphQlClient`. No other type
  constructs GitHub requests or holds the token.
- Formatters render `Models/` types only. They must not read `GitHub/` models,
  so the HTML and Markdown outputs stay derived from the same
  `PullRequestReport`.
- `OpenApi/` changes only the generated document, never what an endpoint sends,
  and depends on nothing else in the project.

## Ambiguities & Contradictions

- Folder names do not match layer roles in two places. The presentation
  formatters (`HtmlReportFormatter`, `MarkdownReportFormatter`) live in
  `Services/` beside the business logic. `Caching/StatusCacheTtl` is CI-verdict
  policy (it reads `NormalizedValues.Ci`) living in the infrastructure folder.
  Neither breaks the import direction above. They make the layer boundary
  implicit rather than visible in the tree.
- `Program.cs` is both the composition root and the presentation layer: endpoint
  handlers, the rate-limit policy and response mapping. That is idiomatic for a
  minimal-API service of this size, not a violation.
