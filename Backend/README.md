# ImAI backend

.NET 10 Minimal API with Clean Architecture, MediatR, Azure OpenAI chat, and SQLite-backed anonymous sessions. Document ingestion remains an explicit stub; file bytes are discarded. Conversations and messages are persisted in SQLite and scoped to the anonymous session. Retrieval is not connected yet.

## Run

From `Backend/`:

```sh
dotnet restore ImAI.slnx
dotnet ef database update --project src/ImAI.Infrastructure --startup-project src/ImAI.Infrastructure
dotnet run --project src/ImAI.Api --launch-profile https
```

Open `https://localhost:7106/swagger` in Development. Trust the local certificate with `dotnet dev-certs https --trust` if needed. HTTPS is the default launch profile because session cookies are Secure. The `http` profile remains available for non-cookie checks. OpenAPI JSON is at `/openapi/v1.json`; documentation is not served in Production.

## Endpoints

| Method | Route | Input | Result | Access |
| --- | --- | --- | --- | --- |
| POST | `/api/sessions` | No body | `sessionId`, `expiresAt`; sets cookie | Public |
| POST | `/api/sessions/validate` | Cookie, no body | `sessionId`, `expiresAt` | Session |
| POST | `/api/sessions/refresh` | Cookie, no body | `sessionId`, `expiresAt`; rotates cookie | Session |
| POST | `/api/ai/chat` | JSON: `query`, optional UUID `conversationId` | `conversationId`, `messageId`, `result`, `source` array | Session |
| POST | `/api/documents` | Multipart `file` | Simulated document receipt, `received-not-stored` | Session |
| GET | `/health` | None | `status: ok` (process liveness) | Public |

Create a session before calling protected endpoints. Browser clients attach the cookie automatically; use `withCredentials: true` in Angular HttpClient or `credentials: 'include'` in fetch. Swagger's same-origin requests also use the cookie. HTTP examples are in `src/ImAI.Api/ImAI.Api.http`.

Queries must contain non-whitespace text. Omitting or sending null `conversationId` starts a new conversation under the authenticated session. Reuse the returned ID on subsequent prompts to continue that conversation. A supplied ID must be non-empty and belong to the current session; unknown and foreign IDs return 404. Every successful exchange saves a user message and an assistant message. The returned `messageId` is the saved assistant message ID. Follow-ups send stored history after the optional summary's sequence cutoff, together with the current query. `source` remains an empty array; retrieved chunks are supplied to the AI request context.

Uploads accept PDF, DOCX, Markdown, TXT, CSV, and JSON extensions. Files must be non-empty and at most 50 MiB. The 51 MiB server request limit includes multipart overhead and derives from the same file-size constant. Extension checks do not inspect document contents.

## Configuration

- `AzureOpenAI:Endpoint`: HTTPS Azure OpenAI resource endpoint.
- `AzureSearch`: binds `Endpoint`, `IndexName`, `VectorFieldName`, `MinimumScore`, and positive `TopK` to `Application/Configuration/AzureSearchOptions`. `TopK` defaults to 5 and `MinimumScore` to 0 when unspecified. The Azure Search client is initialized lazily when `IKnowledgeRetriever` is resolved.
- `AzureOpenAI:ChatDeployment`: deployment name. The shared SDK client is created lazily, so cloud configuration is needed only when chat is used.
- Azure credentials: Development uses `AzureCliCredential` to match the signed-in Azure CLI identity. `AzureOpenAI:TenantId` pins the resource tenant, and optional `AzureOpenAI:AzureCliDirectory` adds a portable CLI directory to the application process PATH. Outside Development, the default credential mode is `Default`. Set `AzureOpenAI:Credential` to `AzureCli` or `Default` explicitly to override it.
- `ConnectionStrings:ImAI`: optional SQLite connection string. Default: `Backend/imai.db` in this checkout, or `imai.db` beside published binaries. `ConnectionStrings__ImAI` overrides both runtime configuration and EF tooling. The design-time factory otherwise uses the default path; it does not load API appsettings files.
- `ConversationContext:SystemInstructions`: required system instructions, configured in API `appsettings.json`. Shared by the conversation context reader and Azure chat service; override through environment-specific configuration or `ConversationContext__SystemInstructions`.
- `ConversationSummary:KLimit`: positive message-count threshold, defaulting to `10` when unspecified. Both user and assistant messages count. Override with `ConversationSummary__KLimit`.
- `ConversationSummary:SystemInstructions` and `ConversationSummary:Prompt`: required instructions for updating conversation summaries, configured in `appsettings.json`. The summary call uses the existing Azure chat client/deployment.
- `ConversationSummary:Queue:Capacity`: positive bounded queue capacity, currently `100` events. Override with `ConversationSummary__Queue__Capacity` and restart the backend.
- `Cors:AllowedOrigins`: exact HTTP(S) origins. Defaults: `http://localhost:4200` and `https://localhost:4200`. CORS and POST origin validation share one normalized configuration. Wildcards, credentials, and non-root paths are rejected.

Use the same site and scheme for frontend and API with SameSite=Lax cookies; different HTTPS localhost ports are supported. The frontend initializes its session and connects chat, conversation history, and conversation deletion to this API. Document management retains its frontend demo implementation.

## Knowledge retrieval

`IKnowledgeRetriever.RetrieveAsync(query, cancellationToken)` is implemented by Infrastructure `Retrieval/AzureSearchKnowledgeRetriever`. It returns `RetrievedKnowledge` records containing `ChunkId`, `Title`, `Content`, and `Score`. Infrastructure DI owns a singleton `SearchClient` and scoped retriever. The client uses the existing Entra `TokenCredential` and API version `2024-07-01`; querying requires the identity to have data-reader access to the index. Azure.Search.Documents 12.0.0 supplies the SDK integration.

The configured index has retrievable fields `chunk_id`, `title`, and `chunk`. Its `text_vector` field is associated with an Azure OpenAI vectorizer. The retriever sends a `VectorizableTextQuery` to `AzureSearch:VectorFieldName`; Azure Search generates the query embedding using that index vectorizer. It does not generate a separate embedding in the application. Only the three text fields are selected, without returning stored vectors.

This is a vector-only query, with both the nearest-neighbor count and result limit set to `TopK`. Results with `@search.score < MinimumScore`, missing scores, or missing chunk ID/content are excluded. The threshold applies to the returned search score, not raw cosine similarity or a hybrid/RRF score. A missing title maps to an empty string. Empty results return an empty list; cancellation and search failures propagate rather than being disguised as no matches. Retrieval query/count/timing/error events are routed to the AI log.

`SendChatQueryHandler` injects `IKnowledgeRetriever`, awaits retrieval for the current query with the request cancellation token, and includes the results in `ConversationContextDto` before `AskAsync`. `RetrievedKnowledge` is a typed list of chunks, preserving their ID, title, content, and score. The existing Azure adapter serializes that list as reference data alongside the previous summary. Empty results allow normal chat to continue; retrieval failure prevents AI generation and persistence of a partial exchange. Ownership and input validation occur before retrieval. Summary generation continues using saved conversation messages without performing additional knowledge retrieval. The HTTP response's `source` array remains unchanged in this phase.

Automated retrieval tests use a controlled HTTP transport through the real SDK to verify the outgoing vector query, projection, score threshold, limit, errors, cancellation, and DI lifetimes. Chat integration tests replace `IKnowledgeRetriever` with controlled results and verify awaiting retrieval, fresh results on follow-up requests, failure handling, and the final structured AI payload. Live read-only retrieval was also verified; its output is saved locally in `TestResults/live-knowledge-smoke.log`.

## File logging

`ILogger<T>` events are written to the console and two separate sets of rolling JSON Lines files under `src/ImAI.Api/logs/` when running from this checkout:

- `ai-chat-YYYYMMDD.jsonl`: chat requests, constructed context, actual AI messages, AI responses, AI errors/cancellations, saved chat exchanges, and events read by the summary worker. Events from `ImAI.Application.Chat`, `ImAI.Infrastructure.Chat`, and `ImAI.Infrastructure.Workers.ConversationSummaries` are routed here.
- `app-YYYYMMDD.jsonl`: HTTP request status/timings, database operations, startup, global exception handling, and other application/framework events. Chat payload events are excluded from this file. HTTP trace IDs still connect the general request status to its AI events.

Each event is routed to one file set, with no duplication between the sets. Files roll daily or at 10 MiB; the latest 14 files are retained independently for each set. Files are flushed on each event and on host disposal. The file provider is registered through DI and does not use a global static logger. Existing `imai-*.jsonl` files are historical logs; new events use the split files after restarting the backend.

`Logging:File` in `appsettings.json` configures `Enabled`, `Path` (application logs), `AiChatPath` (AI chat logs), `FileSizeLimitBytes`, and `RetainedFileCountLimit`. Relative paths resolve against the API content root; absolute paths are supported. The two paths must be different. Environment overrides use keys such as `Logging__File__Path` and `Logging__File__AiChatPath`. Existing `Logging:LogLevel` settings control both console and file output. Log files are excluded from Git.

Each HTTP request receives a logging scope with `TraceId`, `RequestId`, method, and path; its completion records status and elapsed time, including errors handled by the global exception handler. A chat adds `ChatOperationId`, `SessionId`, and the resolved `ConversationId`. Follow an exchange using these structured properties and `EventId.Name`:

1. `ChatRequestReceived`: incoming prompt and requested conversation ID.
2. `ConversationResolved`: resolved conversation and whether it is new.
3. `ChatContextConstructed`: full context DTO, including instructions, summary, recent messages, knowledge, and current message.
4. `AiRequestSending`: actual role/content messages passed to `IChatClient`, in order.
5. `AiResponseReceived`: full returned text, model/response IDs when supplied, and elapsed time; `AiRequestFailed` records exceptions and `AiRequestCancelled` records cancellation.
6. `ChatExchangeSaved`: persisted message IDs, sequences, and total elapsed time. This appears only after successful persistence.
7. `ConversationSummaryPublishAttempt`: acceptance/rejection when the sequence difference exceeds K, with the current sequence, summary checkpoint, difference, and configured K. A full queue reports rejection. `ConversationSummaryPublishFailed` records unexpected publication exceptions without failing the saved chat.
8. `ConversationSummaryEventRead`: the background summary worker has read an event, including its conversation ID, session ID, and queued checkpoint. `ConversationSummaryGenerating` logs the input and sequence boundary; `ConversationSummarySaved` confirms persistence. `ConversationSummarySkipped`, `ConversationSummarySuperseded`, and `ConversationSummaryProcessingFailed` distinguish unnecessary work, a stale result, and a processing failure.

Each file line is one JSON event; prompt/response newlines are escaped inside JSON properties. Full chat content is intentionally logged. Cookies, authorization headers, session tokens, and Azure access tokens are not included in application log payloads. These logs show the messages provided to the SDK, not raw HTTP authentication headers or transport bodies. Server error exceptions continue to be logged by the global exception handler.

## Session behavior

Tokens use 32 cryptographically random bytes encoded as hexadecimal; only their SHA-256 hash is stored. The token is delivered only through `Set-Cookie`: `__Host-ImAI.Session`, `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`, no Domain, seven-day UTC expiry. Service and HTTP responses contain only session metadata. `ISessionTokenWriter` keeps HTTP cookie handling outside Infrastructure.

Authentication validates cookies against SQLite on incoming requests, sets `HttpContext.User` (`ClaimTypes.NameIdentifier`), and exposes `HttpContext.GetCurrentSession()` from `ImAI.Api.Extensions`. Missing, invalid, or expired sessions get 401 on protected routes. Validation does not extend expiry. Refresh atomically replaces the hash and renews expiry for seven days; only one concurrent refresh succeeds.

Rejected requests do not clear cookies: a stale concurrent request must not delete the replacement cookie from a successful refresh. Browser expiry removes expired cookies, and creating a session replaces invalid ones. Session responses and authentication failures are marked `no-store`. Unsafe browser requests from untrusted origins are rejected, including multipart submissions.

## Architecture and review decisions

| Area | Implementation and reason | Pattern |
| --- | --- | --- |
| API | Endpoint classes bind HTTP input; chat and upload delegate to application handlers | Minimal API, thin transport layer |
| Application | One real `SendChatQuery` handler replaces the obsolete dummy request/response path; `ReceiveDocument` handles ingestion validation | Mediator / request-handler pattern through MediatR |
| Infrastructure | Azure, SQLite, session hashing, and storage implement application interfaces | Dependency inversion, adapters |
| Sessions | One metadata response replaces the redundant always-valid DTO; token writing is a separate port | Interface segregation, adapter pattern |
| Conversations | Application handler builds summary-aware context; a specialized store queries by session ownership and atomically saves both messages | MediatR, persistence adapter, optimistic concurrency |
| Refresh | Conditional database update includes the original hash and expiry | Optimistic concurrency / compare-and-swap |
| Azure client | DI owns one thread-safe `IChatClient`; scoped service consumes it | Dependency injection and managed lifetime |
| Persistence | EF Core maps sessions, conversations, messages, and relationships; token hash is indexed | DbContext unit of work, EF migrations |
| HTTP policies | Shared normalized origin configuration; centralized Problem Details trace IDs; cancellations avoid false 500 errors | Middleware pipeline, single responsibility |

Removed `DummyChatResponder`, `IChatResponder`, the obsolete `ChatReply` contract, unused `Azure.Search.Documents`, duplicate nullable/implicit-using project settings, and the unused cookie-clear method. Compiler settings are centralized in `Directory.Build.props`. Fixed test-host disposal and updated regression coverage.

Retained the document storage stub because upload is an active endpoint and real blob integration is deferred. Retained Azure Blob and Microsoft.Extensions.AI packages as previously requested integration dependencies. Retained conversation/message models, schema migrations, the EF design-time factory, authentication, origin checks, and the cookie writer: they support current requirements or the explicitly created database schema. A generic repository layer was not added; it would duplicate EF Core without a current need.

## Verification

```sh
dotnet test ImAI.slnx --configuration Release
dotnet format ImAI.slnx style --verify-no-changes --severity warn
```

Tests cover HTTP contracts, input validation, long queries, cookie security, hash-only storage, expiry, rotation races, missing/invalid sessions, origin validation, global errors, cancellations, client registration, SQLite migrations, and relational foreign keys. Tests use fake chat services and isolated SQLite databases; they do not call Azure.

## API folder organization

- `Middleware/`: request-origin middleware and global exception handler.
- `Authentication/`: anonymous-session authentication handler.
- `Cookies/`: secure session cookie helper.
- `Configuration/`: browser-origin configuration and matching policy.
- `Extensions/`: HttpContext current-session extension.
- `Endpoints/`: Minimal API route definitions.

Each folder has a matching namespace. DI registration lives in dedicated `DependencyInjection/` folders in the API, Application, Infrastructure, and optional SQLite explorer projects. Public entry points are `ApiServiceCollectionExtensions`, `ApplicationServiceCollectionExtensions`, `InfrastructureServiceCollectionExtensions`, and `SqliteExplorerServiceCollectionExtensions`. API file logging and Infrastructure conversation-summary messaging registration also live in their respective `DependencyInjection/` folders; implementation classes and options remain in their feature folders.

## Conversation workflow

1. Call `POST /api/sessions` once and retain the HttpOnly cookie. Calling it again with the same valid cookie reuses the session and does not rotate the token or extend its expiry. A missing/expired cookie requires a new session. Tabs in the same browser profile share the cookie.
2. Send `POST /api/ai/chat` with `{ "query": "Hello" }` to start a conversation. The response includes its `conversationId`.
3. For follow-ups, send `{ "query": "Explain more", "conversationId": "ID_FROM_PREVIOUS_RESPONSE" }` with the same session cookie. The server validates ownership, reads summary-aware context, calls AI, and saves the new exchange.
4. To start another chat, omit `conversationId` again. Both conversations remain associated with the same session and their histories stay separate.

Both message rows and the conversation timestamp are committed together only after the AI call succeeds. Failed AI calls do not leave partial exchanges. `UpdatedAt` acts as an EF concurrency token: if two prompts read the same history and compete to save, one receives 409 and must retry against the updated history. No database transaction is held open while waiting for AI. Session refresh retains conversation ownership because the session ID does not change.

## Conversation context reader

`IConversationContextReader` is an Application abstraction implemented by the scoped Infrastructure `ConversationContextReader`. Call `ReadAsync(sessionId, conversationId, currentMessage, cancellationToken)` to obtain a `ConversationContextDto` from `Application/Dtos`:

```json
{
  "systemInstructions": "You are ImAI, an intelligent portfolio assistant.",
  "conversationSummary": "The user is exploring RAG architecture and Azure AI Search.",
  "recentMessages": [
    { "role": "user", "content": "What is vector search?" },
    { "role": "assistant", "content": "Vector search retrieves information based on semantic similarity." }
  ],
  "retrievedKnowledge": [],
  "currentMessage": "Does Azure AI Search support hybrid search?"
}
```

The reader projects directly from the session-owned conversation and related messages into DTOs using untracked EF queries. It reads the optional summary/cutoff first and then the ordered messages, avoiding a collection projection that requires SQL APPLY on SQLite. Without a summary, `conversationSummary` is empty and the cutoff is zero, so all existing messages are returned. With a summary, it includes only messages with `Sequence > LastSummarizedSequence`. Messages are always in ascending sequence order. Only unknown conversations or those belonging to another session return `null`. A conversation with no messages after the cutoff still returns context with an empty `recentMessages` list. `currentMessage` is supplied by the caller and remains separate from stored history; the reader initializes an empty knowledge list, which the chat handler fills with structured retrieval results before calling AI.

Message sequences start at 1 independently for each conversation and increase by one per message (user, then assistant). A unique `(ConversationId, Sequence)` index enforces uniqueness. The sequence migration backfills existing rows in `CreatedAt`, then `Id` order before creating the index. Run the database update command above for existing databases.

For existing conversations, the chat handler calls the reader before generation and passes `ConversationContextDto` to `IAzureChatService`; a missing conversation is rejected rather than silently replaced with empty history. For a new, unsaved conversation it builds a context with configured instructions and the current query. The Azure adapter sends the configured system instructions, optional JSON summary/knowledge reference data as a user message, recent messages with their actual user/assistant roles, then the current prompt exactly once. Reference data is not promoted to system instructions. The current exchange is saved only after generation succeeds, so it is not duplicated in recent history. The reader does not create or update summaries; the background summary handler does. Knowledge retrieval is performed by the chat handler before generation.

## Conversation summary event contract

The Application layer defines `ConversationSummaryRequestedEvent` in `Dtos/Events`. It contains `ConversationId`, `SessionId`, and `LastSummarizedSequence`, the checkpoint from the existing summary row. A checkpoint of `0` means no messages have been summarized. The event requests generation for messages after this checkpoint; it does not contain a generated summary or the latest message sequence.

`Abstractions/Messaging/IConversationSummaryEventPublisher` groups the messaging port separately from persistence, AI, and session abstractions. Its `bool TryPublish(ConversationSummaryRequestedEvent summaryEvent)` reports whether the request was accepted for processing. A true result is not a guarantee of generation, persistence, or durable delivery; false must be handled by the caller according to the eventual retry policy.

The MediatR `RequestConversationSummaryHandler` in `ConversationSummaries` validates non-empty IDs and a non-negative checkpoint, creates the event, and returns the publisher's acceptance result. It uses the normal Application MediatR registration. Infrastructure supplies the concrete publisher; the temporary deferred-registration factory has been removed.

`SendChatQueryHandler` loads the session-owned conversation with its optional summary, calls AI, and commits both messages before checking the threshold:

```text
currentSequence = saved assistant message sequence
lastSummarizedSequence = summary.LastSummarizedSequence, or 0 if no summary exists
publish when currentSequence - lastSummarizedSequence > ConversationSummary:KLimit
```

The comparison is strictly greater than K. With K=10 and no summary, sequences through 10 do not trigger publication; the next saved exchange reaches sequence 12 and attempts publication with checkpoint 0. Existing summaries are still sent to AI alongside messages after their checkpoint and the current prompt. Failed AI calls and failed/conflicting saves do not publish. Once an exchange is saved, publication rejection or failure is logged and does not change the successful chat response. Publication is attempted again on later qualifying exchanges until the summary checkpoint advances; pending-event deduplication is not implemented.

### Infrastructure channel publisher

`Messaging/ConversationSummaries` contains `ChannelConversationSummaryEventPublisher` and its queue options. Its DI registration extension lives in `Infrastructure/DependencyInjection/ConversationSummaryMessagingExtensions.cs`. `AddInfrastructure` registers a singleton bounded `Channel<ConversationSummaryRequestedEvent>`, a singleton `IConversationSummaryEventPublisher`, and that channel's singleton `ChannelReader<ConversationSummaryRequestedEvent>`. All requests share the same queue. It is configured with `SingleReader=true`, `SingleWriter=false`, and `AllowSynchronousContinuations=false`.

`TryPublish` uses only `ChannelWriter.TryWrite`. It returns immediately: true means the event was enqueued, while false means it was rejected because the queue is full or completed. A full queue drops the incoming event and retains events already queued in FIFO order. No producer waits for queue space or performs reader continuations inline. The channel uses `BoundedChannelFullMode.Wait` specifically so `TryWrite` returns false on a full queue; `WriteAsync` is never used. A drop-mode channel could report success for an event it discarded.

The queue capacity comes from `ConversationSummary:Queue:Capacity` (default 100), validated at startup. This is an in-process, non-durable queue: events are not persisted and are lost when the process stops. Rejection is already logged by the chat handler and does not fail the saved chat.

### Summary background worker

`Workers/ConversationSummaries/ConversationSummaryWorker.cs` implements `BackgroundService`. The messaging DI extension registers it with `AddHostedService`, so the application starts and stops the worker automatically. It is the single consumer of the existing `ChannelReader<ConversationSummaryRequestedEvent>` and awaits `ReadAllAsync(stoppingToken)` without polling.

For each event, it logs `ConversationSummaryEventRead`, creates an async DI scope, and dispatches the Application `GenerateConversationSummaryHandler` through MediatR. Each event gets its own scoped DbContext. The handler reads the session-owned conversation's latest summary and version through `IConversationSummaryStore`, then projects messages with `Sequence > LastSummarizedSequence` in ascending order into `ConversationSummarySnapshotDto`. With no summary, the checkpoint is zero. The checkpoint carried by a queued event is only a hint: the current database checkpoint is always used. Unknown/foreign conversations and snapshots with no new messages are skipped before calling AI.

The handler builds `ConversationContextDto` with the configured summarization instructions, previous summary, ordered user/assistant messages, and summary-generation prompt. The existing `IAzureChatService` sends it to the configured Azure chat model and logs its request and response. This summary request does not add chat message rows. Empty or failed AI responses leave the stored summary unchanged.

`ConversationSummaryStore` creates a summary row when absent or updates its content, `LastSummarizedSequence`, `Version`, and `UpdatedAt`. The checkpoint is the final message sequence in the input snapshot, not a later database maximum: messages arriving during generation remain unsummarized for the next update. Only the short save step uses a transaction; no database transaction is held during the AI call. Existing rows are conditionally updated against the read version and checkpoint. A concurrent summary change, creation, or conversation deletion causes the stale result to be discarded rather than overwriting newer state. No schema changes are needed.

Reading removes an event from the queue. Normal shutdown cancellation is handled without an error, and normally completed channels finish after buffered events are processed. Per-event failures are logged and the worker continues to the next event. Delivery and retries remain best-effort; a later qualifying chat can publish another request after a failure. All worker, summary-generation, and AI request/response logs use the AI log file.

Tests cover shared queue lifetime, FIFO/rejection, concurrent writers, worker shutdown and failure isolation, and the full HTTP chat-to-summary-persistence flow. Summary tests use isolated SQLite databases and fake AI responses to verify creation/update, duplicate events, sequence boundaries, arrivals during generation, session ownership, empty/failed responses, and concurrent summary updates or conversation deletion. The full-queue HTTP test stops the consumer deliberately so queue saturation is deterministic.

## Temporary SQLite explorer

Open **https://localhost:7106/dev/database** while running the backend in Development. The explorer is a separate optional project in `tools/ImAI.SqliteExplorer`, mounted by extension methods in `Program.cs`. It reads the same effective SQLite connection string as `ImAiDbContext`; there is no copied database or separate connection configuration.

- The browser view lists tables/views and columns, previews table rows, and runs SQL queries with horizontally scrollable results. Use Ctrl/Cmd+Enter to run the editor query.
- `GET /dev/database/tables` returns table and column metadata; `POST /dev/database/query` accepts `{ "sql": "SELECT * FROM ChatMessage ORDER BY ConversationId, Sequence" }` and returns `columns`, `rows`, and `truncated`.
- Backend development code can inject the scoped `ImAI.SqliteExplorer.ISqliteExplorer` and call `GetTablesAsync(cancellationToken)` or `QueryAsync(sql, cancellationToken)`. These operations use the same read-only implementation as the browser endpoints.
- Queries accept one SELECT, WITH, or EXPLAIN statement and return at most 500 rows. The SQLite connection itself uses `Mode=ReadOnly` and `PRAGMA query_only=ON`, including when used directly from backend code. Write statements and multiple statements are rejected. No authentication/session cookie is needed for this local development tool; it requires a localhost request and same-origin browser access. Responses are not cached, and endpoints are omitted from OpenAPI.
- `SqliteExplorer:Enabled` in `appsettings.Development.json` controls the component. Set it to `false` and restart to disable it. It is never mapped outside Development, even if the flag is enabled.

To remove the component entirely, delete its `AddSqliteExplorer` block and `MapSqliteExplorer()` call (and associated usings) in `Program.cs`, remove the API project reference and solution entry, delete `tools/ImAI.SqliteExplorer`, remove its tests, and delete the `SqliteExplorer` configuration section. Application, Domain, and Infrastructure do not reference this tool and need no changes.

## Conversation history endpoints

- `GET /api/conversations`: lists the current session's saved conversations.
- `GET /api/conversations/{id}`: loads that session's conversation and ordered messages.
- `DELETE /api/conversations/{id}`: deletes the conversation, its messages, and its summary in a single transaction.

All require the session cookie. Unknown and foreign conversation IDs return 404. The frontend loads this list when the chat screen opens, loads messages when a saved conversation is selected, and retains each returned conversation ID independently for follow-up prompts.

## Troubleshooting live AI authentication

If chat fails while session creation succeeds, check the backend terminal exception. The former CLI-only configuration failed with `Azure CLI not installed`. The backend now uses `DefaultAzureCredential`; it still needs a valid Azure identity with access to the OpenAI resource. For Azure CLI, install it and run `az login`, then restart the backend from a new terminal so PATH and credentials are available. Missing Azure credentials produce a 503 Problem Details response with a safe message; detailed credential errors stay in server logs.

## Azure OpenAI 401 investigation (2026-11-24)

The repository DI pipeline reproduced 401 while a raw REST request and the SDK adapter using the CLI credential succeeded. `DefaultAzureCredential` selected `VisualStudioCredential` rather than the CLI identity. Its token tenant was `f8cdef31-a31e-4b4a-93e4-5f571e91255a`, while the working CLI token tenant was `e140db0a-9392-48f3-9a07-3ef59e125f23`. Both requested the Cognitive Services audience; identity selection, not an incorrect scope, caused the observed 401.

Runtime inspection found one `IChatClient` registration and no API user-secrets ID. Endpoint and deployment came from `appsettings.Development.json`, with no environment overrides for those keys in the inspected process. The portable CLI directory was absent from the inherited PATH. Development now explicitly selects `AzureCliCredential`, pins the resource tenant, and supports the configured portable directory without changing the machine PATH. The client explicitly uses API version `2024-10-21` and `AzureOpenAIAudience.AzurePublicCloud`, producing scope `https://cognitiveservices.azure.com/.default`. Non-secret endpoint/deployment/credential/tenant configuration is logged when the lazy client is created.

Verified using the unchanged Azure.AI.OpenAI 2.1.0, Azure.Identity 1.21.0, OpenAI 2.14.0, Microsoft.Extensions.AI.OpenAI 11.0.0 and System.ClientModel 1.15.0 dependency set:

| Isolation layer | Result |
| --- | --- |
| AzureCliCredential token acquisition | Succeeded; correct resource tenant and Cognitive Services audience |
| Raw HTTP with that token | 200 |
| AzureOpenAIClient binary-content request without adapter | 200 |
| AzureOpenAIClient strongly typed request without adapter | MissingMethodException for ChatCompletionOptions.get_SerializedAdditionalRawData before HTTP; separate version-compatibility issue |
| Microsoft.Extensions.AI adapter using CLI | Succeeded |
| Original DI with DefaultAzureCredential | Visual Studio identity selected; HTTP 401 |
| Fixed application DI/service pipeline | Succeeded |
| Actual session-authenticated ImAI HTTP endpoint | First/follow-up prompts 200; same conversation; four persisted messages; diagnostic conversation deleted afterward |

All emitted SDK/REST chat requests targeted `https://aoai-imai-dev.openai.azure.com/openai/deployments/gpt-4.1-mini/chat/completions?api-version=2024-10-21`. No package upgrades were made: the strongly typed overload compatibility problem does not affect the active adapter path and should be addressed separately before using that overload.

The manual tool `dotnet run --project tools/AzureDiagnostics` reproduces the individual layers using existing project references. It makes small live Azure requests (normal inference charges apply), prints configuration provenance, requested scopes, tenant/audience and an identity fingerprint, and never prints access tokens or Authorization header values. The DefaultAzureCredential comparison intentionally exercises the former identity-selection behavior; its failure is not an automated test failure. The tool is excluded from the solution and normal CI tests.
