# Altinn Events

Create and subscribe to events from apps or other sources.
Documentation: https://docs.altinn.studio/events

## Build status
[![Events build status](https://dev.azure.com/brreg/altinn-studio/_apis/build/status/altinn-platform/events-master?label=altinn/events)](https://dev.azure.com/brreg/altinn-studio/_build/latest?definitionId=136)


## Getting Started

The quickest way to run the Events API locally is the [Aspire app host](tools/aspire/README.md): `cd tools/aspire && aspire run` starts the API with PostgreSQL, the Service Bus emulator, a local Key Vault and mocks for tokens, Register, Authorization and webhooks. The steps below set things up by hand.

These instructions will get you a copy of the events component up and running on your machine for development and testing purposes.

### Prerequisites

1. [.NET 11.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) (11.0.100 or later, as specified in `global.json`)
2. Newest [Git](https://git-scm.com/downloads)
3. A code editor - we like [Visual Studio Code](https://code.visualstudio.com/download)
   - Install [Azure Functions extension](https://marketplace.visualstudio.com/items?itemName=ms-azuretools.vscode-azurefunctions). You can also install the [Azure Tools extension pack](https://marketplace.visualstudio.com/items?itemName=ms-vscode.vscode-node-azure-pack), which is recommended for working with Azure resources.
   - Also install [recommended extensions](https://code.visualstudio.com/docs/editor/extension-marketplace#_workspace-recommended-extensions) (e.g. [C#](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp))
4. [Podman](https://podman.io/) or another container tool such as Docker Desktop
5. [PostgreSQL](https://www.postgresql.org/download/)
6. [pgAdmin](https://www.pgadmin.org/download/)
7. Install [Azurite](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite?tabs=visual-studio%2Cblob-storage#install-azurite)
8. Install [Azure Functions Core Tool](https://learn.microsoft.com/en-us/azure/azure-functions/functions-run-local?tabs=windows%2Cisolated-process%2Cnode-v4%2Cpython-v2%2Chttp-trigger%2Ccontainer-apps&pivots=programming-language-powershell#install-the-azure-functions-core-tools)

### Setting up PostgreSQL

Ensure that both PostgreSQL and pgAdmin have been installed and start pgAdmin.

In pgAdmin
- Create database _eventsdb_
- Create the following users with password: _Password_ (see privileges in parentheses)
  - platform_events_admin (superuser, canlogin)
  - platform_events (canlogin)

A more detailed description of the database setup is available in [our developer handbook](https://docs.altinn.studio/community/contributing/handbook/postgres/)

### Setting up Azure Service Bus Emulator
Ensure Podman is installed and running. From the repository root, navigate to the emulator directory and run:

```bash
cd emulator
podman compose up -d
```

### Cloning the application

Clone [Altinn Events repo](https://github.com/Altinn/altinn-events) and navigate to the folder.

```bash
git clone https://github.com/Altinn/altinn-events
cd altinn-events
```

### Running the application in a docker container

- [Start Azurite](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite?tabs=visual-studio%2Cblob-storage#run-azurite)

- Start Altinn Events docker container run the command

  ```cmd
  podman compose up -d --build
  ```

- To stop the container running Altinn Events run the command

  ```cmd
  podman stop altinn-events
  ```

The events solution is now available locally at http://localhost:5080/.
To access swagger use http://localhost:5080/swagger.

### Running the application with .NET

The Events components can be run locally when developing/debugging. Follow the install steps above if this has not already been done.

- [Start Azurite](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite?tabs=visual-studio%2Cblob-storage#run-azurite)

- Navigate to _src/Events_, and build and run the code from there, or run the solution using you selected code editor

  ```cmd
  cd src/Events
  dotnet run
  ```

The events solution is now available locally at http://localhost:5080/.
To access swagger use http://localhost:5080/swagger.

### Running functions

The isolated worker targets .NET 11 and uses `Azure.Functions.Sdk` instead of
`Microsoft.Azure.Functions.Worker.Sdk`, following the [SDK migration guide](https://www.nuget.org/packages/Azure.Functions.Sdk#readme-body-tab).
Use Azure Functions Core Tools and a deployed Functions runtime configured to support .NET 11 isolated workers.

- [Start Azurite](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite?tabs=visual-studio%2Cblob-storage#run-azurite)

Start Altinn Events Functions
```bash
cd src/Events.Functions
func start
```

#### Integration tests that require Azurite
Some integration tests require Azurite to run. They are tagged with a custom attribute and will be skipped unless the environment variable `ENABLE_AZURITE_TESTS` is set to `1` or `true`.

To run them locally:
1. Start Azurite.
2. Set `ENABLE_AZURITE_TESTS`.
3. Run the tests from your Test Explorer or via CLI:

   Windows (PowerShell):
   ```powershell
   $env:ENABLE_AZURITE_TESTS = "1"
   dotnet test test/Altinn.Platform.Events.Functions.Tests
   ```

   macOS/Linux (bash/zsh):
   ```bash
   export ENABLE_AZURITE_TESTS=1
   dotnet test test/Altinn.Platform.Events.Functions.Tests
   ```

## Outbound delivery

The Events API forwards every registered event from the database to the outbound Azure Service Bus queue
(`WolverineSettings:OutboundQueueName`, `altinn.events.outbound`). There is no Storage Queue fallback.

### Startup validation

The Events API refuses to start, with an error naming the configuration key, when:

- `WolverineSettings:ServiceBusConnectionString` is missing or is not a valid Azure Service Bus connection string.
- `WolverineSettings:OutboundQueueName` is empty.
- `WolverineSettings:RegistrationQueueName` or `WolverineSettings:ValidationQueueName` is empty while a publisher or listener for that queue is enabled.
- A listener is enabled with a listener count below 1, or below 0 when listener counts are managed dynamically
  (`PostgreSQLSettings:EnableDBConnection` is on). With dynamic counts, 0 pauses the listener.

### Who consumes the outbound queue

Exactly one app consumes the outbound queue at a time:

| Phase | Events.Functions `WolverineSettings:EnableOutboundListener` | Events API `WolverineSettings:EnableOutboundListener` |
| --- | --- | --- |
| Now: Events.Functions owns outbound delivery | `true` | `false` |
| After the cutover in [#1076](https://github.com/Altinn/altinn-events/issues/1076) | removed with Events.Functions | `true` |

Cut over sequentially, not with an overlap: turn the Events.Functions listener off first, then turn the Events API
listener on. Service Bus holds the messages in between. See #1076 for why.

Each app validates only its own settings. The Events API cannot see whether the Events.Functions listener is on,
so startup validation cannot detect a deployment where nobody (or both apps) consumes the outbound queue. After
changing either flag, check that the outbound queue's active message count drains and that webhooks are delivered.
Once #1076 is done and Events.Functions is gone, make the Events API listener mandatory: remove the flag, or
require it in `WolverineSettingsValidator`.

The Events API no longer writes to the legacy `events-outbound` Storage Queue. The `EventsOutbound` queue-triggered
function in Events.Functions stays only to drain messages already in that queue, including its back-off retries.
Remove it once the queue is empty.
