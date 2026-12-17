# WorkshopLabManager

## Overview

`WorkshopLabManager` is a .NET console application for provisioning, publishing, managing, and distributing personalized Azure-based workshop lab environments for attendees.

The solution automates the end-to-end lifecycle of workshop infrastructure, including:

- Azure Virtual Machine cloning and deployment
- [On-demand Azure Bastion connectivity](#on-demand-azure-bastion-connectivity) for attendees who cannot use native RDP
- Azure Compute Gallery image publishing and regional replication
- Azure SQL Database provisioning
- Azure Event Hub namespace and SAS token creation
- Azure Storage Account provisioning
- Attendee resource tracking
- Automated attendee email delivery
- Resource listing and cleanup
- Multi-region VM distribution and capacity balancing

The application is designed for instructor-led technical workshops where every attendee requires isolated cloud resources.

---

# High-Level Architecture

The application is structured around several major concepts:

| Component | Responsibility |
|---|---|
| `Program.cs` | Application entry point and interactive console UI |
| `Context.cs` | Global runtime state container, including the shared Azure credential |
| `AppConfig.cs` | Strongly typed configuration model |
| `Managers/*` | High-level orchestration and workflows |
| `Helpers/*` | Azure resource helper utilities |
| `AttendeeInfo.cs` | Per-attendee resource metadata |
| `Attendees.csv` | Source attendee roster |
| `AttendeeResources.csv` | Generated attendee resource inventory |

The system uses:

- Azure Resource Manager SDK
- Azure Identity authentication using `VisualStudioCredential`
- Authenticated Azure Resource Manager REST API calls for Bastion Shareable Links
- Parallel asynchronous provisioning
- SMTP email delivery
- Azure Compute Gallery image replication

---

# Application Workflow

## Primary Lifecycle

The expected operational workflow is:

1. Configure application settings
2. Create or prepare source VM
3. Publish source VM image to Azure Compute Gallery
4. Replicate image to target Azure regions
5. Create attendee resources
6. Generate attendee resource inventory
7. Email attendees personalized credentials and endpoints
8. List resources as needed
9. Enable Bastion on demand for individual attendees who need browser-based access
10. Delete resources after workshop completion, including any Bastion infrastructure

---

# Console Menu System

The application exposes an interactive command-driven console UI.

## Main Menu Commands

| Command | Description |
|---|---|
| `V` | View configuration |
| `A` | Show attendee list |
| `L` | List attendee resources |
| `C` | Create attendee resources |
| `B` | Enable Bastion for an individual attendee or retrieve an existing Shareable Link |
| `D` | Delete attendee resources |
| `E` | Email attendees |
| `P` | Publish VM image and replicate |
| `Q` | Quit |

The `C`, `D`, and `E` commands optionally accept a specific attendee name. The `B` command **requires** an attendee name and never provisions Bastion for all attendees.

Example:

```text
C JohnSmith
```

This provisions resources for only one attendee. For browser-based access to an existing attendee VM, use `B JohnSmith`.

---

# Core Runtime Initialization

## `Program.InitializeApplication()`

Initialization performs:

### 1. Display startup banner

```csharp
Workshop Lab Manager
```

### 2. Load attendee list

Reads:

```text
Attendees.csv
```

Each row:

```csv
Name,Email
```

Blank lines and comment lines beginning with `#` are ignored.

### 3. Load configuration

Configuration sources:

- `appsettings.json`
- User secrets (optional)

### 4. Authenticate to Azure

Authentication uses the Azure account configured in Visual Studio:

```csharp
var credential = new VisualStudioCredential();
var armClient = new ArmClient(credential);
```

Sign in to Visual Studio with an account that has access to the intended Azure subscription. Configure the account through **Tools > Options > Azure Service Authentication** as appropriate for your Visual Studio version. The current implementation does not require `az login`.

### 5. Resolve Azure subscription and resource groups

The application loads:

- Source resource group
- Target resource group
- Subscription metadata

### 6. Build shared runtime context

Stored in:

```csharp
Program.Context
```

The context also retains the original credential as a `TokenCredential`, allowing both the Azure SDK and direct ARM REST calls to reuse the same authenticated identity.

---

# Configuration System

## `AppConfig.cs`

The configuration model is strongly typed and organized into logical sections.

---

## Root Configuration

| Property | Purpose |
|---|---|
| `WorkshopName` | Display name used in emails |
| `SourceResourceGroupName` | Resource group containing source VM |
| `TargetResourceGroupName` | Resource group receiving attendee resources |
| `TargetRegionName` | Primary Azure region |

---

# Virtual Machine Configuration

## `VirtualMachineConfig`

Controls VM publishing and attendee VM creation.

### Key Sections

- Publish configuration
- Clone configuration
- Credentials configuration

---

## Publish Configuration

### Purpose

Controls Compute Gallery image publishing and replication.

### Properties

| Property | Description |
|---|---|
| `SourceVmName` | Golden/source VM |
| `SnapshotName` | Snapshot resource name |
| `GalleryName` | Azure Compute Gallery name |
| `ImageName` | Shared image definition |
| `ImageVersion` | Gallery image version |
| `TargetRegionNames` | Replication target regions |

---

## Clone Configuration

### Purpose

Controls attendee VM deployment.

### Properties

| Property | Description |
|---|---|
| `VmSize` | Azure VM SKU |
| `MaxVmsPerRegion` | Capacity per region |
| `VmNamePrefix` | VM naming prefix |

---

## Credentials Configuration

### Purpose

Administrative VM login credentials.

### Properties

| Property | Description |
|---|---|
| `AdminUsername` | Local administrator |
| `AdminPassword` | VM password |

---

# SQL Database Configuration

## `SqlDatabaseConfig`

Controls Azure SQL provisioning.

### Features

- SQL Server creation
- Empty database creation
- AdventureWorks copy/import support

### Properties

| Property | Description |
|---|---|
| `ServerNamePrefix` | SQL server naming prefix |
| `Username` | SQL admin username |
| `Password` | SQL admin password |
| `DatabaseSku` | Azure SQL SKU |
| `AdventureWorks.SourceServerName` | Source database server |
| `AdventureWorks.DatabaseName` | Source database name |

---

# Event Hub Configuration

## `EventHubConfig`

Controls Event Hub provisioning.

### Features

- Namespace creation
- Event Hub creation
- SAS token generation

### Properties

| Property | Description |
|---|---|
| `NamespaceNamePrefix` | Namespace prefix |
| `EventHubName` | Event Hub name |
| `PolicyName` | SAS policy |
| `SasTokenExpirationDays` | SAS validity duration |

---

# Storage Configuration

## `StorageConfig`

Controls Azure Storage provisioning.

### Properties

| Property | Description |
|---|---|
| `AccountName` | Naming prefix |
| `ContainerName` | Blob container name |

---

# Email Configuration

## `EmailConfig`

Controls SMTP-based attendee email delivery.

### Properties

| Property | Description |
|---|---|
| `SmtpHost` | SMTP server |
| `SmtpPort` | SMTP port |
| `SmtpUsername` | SMTP username |
| `SmtpPassword` | SMTP password |
| `FromDisplayName` | Sender display name |
| `TestRecipient` | Override recipient |
| `EnableTestRecipient` | Enable email redirection |

---

# Manager Classes

# `ResourceCreationManager`

This is the primary orchestration engine for attendee provisioning.

---

## Major Responsibilities

- Parallelized provisioning
- Region balancing
- Capacity validation
- Resource inventory generation
- Resource orchestration

---

## Provisioning Flow

### 1. Validate regional capacity

Capacity formula:

```text
capacity = regions × maxVmsPerRegion
```

If attendees exceed capacity:

```csharp
throw new InvalidOperationException(...)
```

---

### 2. Assign attendees to regions

Attendees are distributed across configured Azure regions.

This prevents over-concentration of VMs in a single region.

---

### 3. Parallel provisioning

Uses:

```csharp
Parallel.ForEachAsync(...)
```

with:

```csharp
MaxDegreeOfParallelism = 10
```

This dramatically improves provisioning speed.

---

## Provisioned Resource Types

Depending on configuration flags:

| Resource Type | Optional |
|---|---|
| Virtual Machines | Yes |
| SQL Databases | Yes |
| Event Hubs | Yes |
| Storage Accounts | Yes |

---

## Output Generation

After provisioning:

```text
AttendeeResources.csv
```

is generated.

This file becomes the authoritative attendee resource inventory.

Columns include:

```csv
AttendeeName,
EmailAddress,
SqlDatabaseServerName,
EventHubNamespaceName,
EventHubSasToken,
StorageAccountConnectionString,
VirtualMachineIpAddress
```

---

# Virtual Machine Provisioning

## `VirtualMachineHelper`

Handles attendee VM deployment.

---

## Major Operations

### VNet/Subnet creation

Creates an isolated VNet for each attendee VM, with a deterministic IPv4 `/16` address space and a `/24` default subnet. Bastion, when requested, uses a separate subnet within that same VNet.

### NSG creation

Automatically provisions an inbound TCP 3389 rule for native RDP. The current workshop configuration permits RDP from any source; restrict source IP ranges where practical and use strong VM credentials.

### Public IP creation

Each attendee VM receives a public IP.

### NIC creation

Creates VM network interfaces.

### VM creation

Deploys VM from replicated gallery image.

---

## Naming Convention

VMs follow:

```text
vm-sql-hol-attendee-{identifier}
```

Public IPs:

```text
{vm-name}-pip
```

---

# On-Demand Azure Bastion Connectivity

## Motivation

Native Remote Desktop (RDP) remains the default way for attendees to access their Azure-hosted Windows VMs. In an instructor-led workshop, however, an attendee may arrive with a corporate laptop that blocks outbound RDP traffic or prevents use of a Remote Desktop client. A Mac user may also arrive without an RDP client installed.

Azure Bastion provides an alternative: send the attendee a Shareable Link and they can connect to their existing Windows desktop directly from a supported web browser, without installing an RDP client or signing in to Azure.

Rather than deploy billable Bastion infrastructure for every attendee in advance, WorkshopLabManager provisions **Azure Bastion Standard on demand, for an individual attendee only**. This preserves the existing workflow and avoids unnecessary Bastion costs when native RDP works for everyone.

## Using the B Command

From the main menu, enter:

```text
B John Doe 01
```

Confirm the operation when prompted. The attendee VM must already exist. No Bastion resources are created when running the normal `C` command, and `B` without an attendee name is rejected.

The application provisions the necessary infrastructure, creates or retrieves a Shareable Link, and displays the browser connection URL in the console. The link is not written to `AttendeeResources.csv` or sent automatically by the `E` command.

Initial deployments in live testing took approximately 13 minutes. Link generation took seconds once the Bastion host was ready. These are observed timings, not guarantees. Running `B` again for the same attendee reuses a compatible, successfully provisioned Bastion host and its existing Shareable Link, if present.

> [!TIP]
> During a workshop, run `B` in a separate instance of WorkshopLabManager so that you can continue adding or emailing attendees in the main instance while Azure provisions Bastion. Avoid concurrent operations against the same attendee, and avoid concurrent `C` commands because they share the attendee inventory file.

## Instructions for the Attendee

1. Open the Shareable Link supplied privately by the instructor in a supported browser, such as Chrome or Microsoft Edge.
2. Select RDP if prompted, and enter the same Windows username and password provided for the workshop VM.
3. Click **Connect** to access the remote desktop in the browser.

An Azure account, Azure portal access, and a native RDP client are not required. The browser connects over HTTPS/secure WebSockets on TCP 443; Bastion connects to the VM using its private network connection. Corporate policies may still restrict browser-based remote access or WebSockets. Attendees should follow their organization's security policies and, when practical, use a personal laptop as recommended before the workshop.

Native RDP remains available through the VM's original public IP. Disconnecting (rather than signing out) and reconnecting through Bastion with the same Windows credentials can resume the existing Windows session, including open applications and unsaved work, subject to Windows session policies. This was verified during live testing with SSMS and Visual Studio.

## Infrastructure and Architecture

Bastion is deployed in the attendee VM's existing Azure region and VNet. The following resources are created only when needed:

| Resource | Name / configuration |
|---|---|
| Dedicated subnet | `AzureBastionSubnet` — first IPv4 `/26` in the attendee's `/16` VNet |
| Bastion public IP | `{vm-name}-bastion-pip` — Standard SKU, static allocation |
| Bastion host | `{vm-name}-bastion` — Standard SKU, two scale units, Shareable Links enabled |

The original VM, OS disk, NIC, NSG, public IP and default subnet remain unchanged.

```mermaid
flowchart LR
    R[Native RDP client] -->|TCP 3389| P[Original VM public IP]
    W[Web browser] -->|HTTPS / WSS 443| BP[Bastion public IP]
    subgraph VNet[Attendee virtual network]
        subgraph BS[AzureBastionSubnet /26]
            B[Bastion Standard]
        end
        subgraph DS[Default subnet /24]
            VM[Windows workshop VM]
        end
        B -->|Private RDP| VM
    end
    P --> VM
    BP --> B
```

### Implementation

- [`BastionManager.cs`](WorkshopLabManager/Managers/BastionManager.cs) handles the `B` command, confirmation, workflow orchestration, error reporting and display of the connection URL.
- [`BastionHelper.cs`](WorkshopLabManager/Helpers/BastionHelper.cs) verifies the VM exists, ensures the subnet and public IP, provisions or reuses the Bastion host, generates or retrieves Shareable Links, and deletes Bastion resources.
- [`Context.cs`](WorkshopLabManager/Context.cs) retains the existing `TokenCredential` for authenticated ARM REST calls.
- [`ResourceDeletionManager.cs`](WorkshopLabManager/Managers/ResourceDeletionManager.cs) discovers VM/Bastion environments, including separately named Bastion hosts and public IPs that may remain after a VM has been deleted.
- [`VirtualMachineHelper.cs`](WorkshopLabManager/Helpers/VirtualMachineHelper.cs) integrates Bastion cleanup into the existing VM deletion workflow.

Infrastructure creation and deletion use the Azure Resource Manager SDK for .NET. Shareable Link retrieval and creation use the ARM REST operations `getShareableLinks` and `createShareableLinks` (network API version `2026-03-01`), authenticated using the same Azure credential as the SDK.

The REST implementation handles HTTP 202 responses by polling the operation's Location URL, respects Retry-After when provided, and handles Azure's specific `BastionShareabeLinksNotFound` error code (including the spelling returned by Azure) as an expected result when retrieving a link before it has been created. Other errors are reported rather than silently ignored.

## Cost and Cleanup

Bastion Standard and its dedicated public IP incur Azure charges while provisioned, even when the attendee disconnects or the VM is stopped/deallocated. The `B` command displays a cost warning and requires confirmation. See [Azure Bastion pricing](https://azure.microsoft.com/pricing/details/azure-bastion/) for applicable rates.

The existing deletion commands automatically include Bastion infrastructure:

```text
D John Doe 01
D
```

The first deletes one attendee environment; the second deletes all discovered attendee environments and other configured workshop resource types. Bastion is deleted before its dedicated public IP and before the existing VM/network cleanup. Deleting the attendee VNet also removes its subnets. A Bastion deployment is counted as part of its attendee environment, not as an additional deletion target.

Always verify that the target resource group is empty in the Azure portal after the workshop and remove any remaining workshop resources manually. Cleanup is best-effort and Azure operations can fail; the final processed-target count is not a guarantee that every deletion succeeded.

## Manual Recovery and Troubleshooting

If Bastion provisioning fails, first inspect the attendee resources in the Azure portal. A subsequent `B` command can reuse a previously created subnet and public IP when no Bastion host exists. If an existing Bastion host is incompatible (not Standard, Shareable Links disabled, or provisioning state not Succeeded), the application refuses to reuse it. Allow in-progress operations to finish before retrying or performing cleanup. An otherwise healthy Standard host with Shareable Links disabled can be corrected in its Configuration page.

### Remove Bastion Without Deleting the Attendee VM

During a workshop, if you need to remove failed or unwanted Bastion infrastructure while preserving the attendee's work:

1. Open the configured **target** resource group in the Azure portal and filter by the attendee's VM name.
2. Delete `{vm-name}-bastion`, if present, and confirm that deletion has completed.
3. Delete `{vm-name}-bastion-pip`, if present. **Do not delete `{vm-name}-pip`**, which is the VM's original public IP.
4. Open `{vm-name}-vnet` and select **Subnets**. Delete only `AzureBastionSubnet`, if present. Leave the `default` subnet and VNet intact.
5. Verify native RDP connectivity using the original VM public IP. If Bastion is still needed, run `B <attendee name>` again.

Do not use `D <attendee name>` for this procedure: it deletes the attendee VM and its associated resources as well as Bastion.

### Visual Studio Debugger / Azure SDK Issue

With `Azure.ResourceManager.Network` version `1.15.0`, the following error was encountered when creating a Standard Bastion host under the Visual Studio debugger:

```text
HTTP 400 (Bad Request)
NetworkAclsOnlySupportedInDeveloperSku
The networkAcls property is only available in Developer Sku.
```

The SDK's `BastionHostData.NetworkAclsIPRules` getter initializes an internal ACL object that can then be serialized into the REST request, even without adding any rules. Standard does not support that property. The error was reproduced deliberately by reading the getter before deployment while running without the debugger. This strongly supports, but does not conclusively prove, that implicit debugger property evaluation caused the original failure.

**Workaround:** Run WorkshopLabManager using **Ctrl+F5** (Start Without Debugging), or avoid inspecting the affected property while debugging. Visual Studio also offers the setting **Tools > Options > Debugging > General > Enable property evaluation and other implicit function calls**; disabling it prevents automatic property evaluation. Do not add an explicit read of `NetworkAclsIPRules` to the provisioning code for Standard Bastion.

## Validation

Live Azure testing verified the following:

- Normal attendee provisioning without Bastion, and successful independent on-demand deployments for two attendees.
- Missing and nonexistent attendee handling, Shareable Link creation and reuse, and recovery from partial provisioning.
- Browser access without Azure authentication, preservation of native RDP, and Windows session continuity between the two connection methods.
- Detection of an incompatible Bastion configuration and manual removal of partial Bastion infrastructure while preserving the VM.
- Individual and global resource deletion, including Bastion, with the target resource group confirmed empty afterward.
- A subsequent 27-attendee deployment completed without provisioning errors. A before/after performance spot check on one VM found acceptable performance through both native RDP and Bastion. This was a functional spot check, not a formal benchmark.

Automated discovery of orphaned Bastion resources whose VM is already absent is implemented, but that particular scenario was not independently exercised in the live tests.

---

# Image Publishing System

# `VirtualMachinePublishManager`

This manager handles image lifecycle operations.

---

## 10-Step Publishing Workflow

### Step 1 — Discover Source VM

Retrieves source VM metadata.

---

### Step 2 — Deallocate VM

The VM must be stopped/deallocated before snapshot creation.

---

### Step 3 — Resolve OS Disk

Obtains managed OS disk ID.

---

### Step 4 — Create Snapshot

Creates managed disk snapshot using:

```csharp
DiskCreateOption.Copy
```

---

### Step 5 — Create/Get Azure Compute Gallery

Creates gallery if necessary.

---

### Step 6 — Create/Get Image Definition

Defines:

- OS type
- Hyper-V generation
- Trusted Launch support
- Publisher/Offer/SKU metadata

---

### Step 7 — Delete Existing Image Version

Ensures clean republishing.

---

### Step 8 — Publish New Image Version

Creates image version from snapshot.

---

### Step 9 — Replicate Across Regions

Replicates image to all configured regions.

---

### Step 10 — Cleanup and Completion

Reports total elapsed publishing time.

---

# Email Delivery System

# `EmailDeliveryManager`

Provides attendee communication automation.

---

## Email Workflow

### 1. Load attendee inventory

Reads:

```text
AttendeeResources.csv
```

---

### 2. Resolve current VM IPs

Fetches public IP addresses dynamically.

---

### 3. Build HTML email

Generates formatted HTML email content.

---

### 4. Send SMTP email

Uses:

```csharp
SmtpClient
```

with SSL enabled.

---

## Email Contents

The email may include:

- RDP connection information
- VM credentials
- SQL server information
- Event Hub SAS tokens
- Storage connection strings

---

## Test Recipient Feature

When enabled:

```json
"EnableTestRecipient": true
```

all emails are redirected to:

```json
"TestRecipient"
```

This is useful during testing.

---

# Resource Listing

# `ResourceListManager`

Provides inventory visibility.

---

## Responsibilities

- Enumerate attendee VMs
- Resolve public IP addresses
- Display attendee resource status

---

# Resource Deletion

# `ResourceDeletionManager`

Handles workshop cleanup.

---

## Responsibilities

- Discover attendee VM/Bastion environments by VM name and Bastion resource naming conventions
- Delete Bastion hosts and their dedicated public IPs before deleting the associated VM environment
- Delete attendee VMs, OS disks and per-attendee networking
- Delete SQL servers/databases
- Delete Event Hub namespaces
- Delete Storage Accounts

---

## Safety Mechanisms

Deletion operations require explicit console confirmation. The global `D` command processes attendee VM/Bastion environments in parallel (maximum degree of parallelism 20 for the VM deletion loop). Always verify the target resource group is empty after cleanup.

---

# Helper Classes

# `BastionHelper`

Provides on-demand Bastion provisioning, authenticated Shareable Link REST operations, and dependency-aware Bastion cleanup. See [On-Demand Azure Bastion Connectivity](#on-demand-azure-bastion-connectivity).

---

# `ConsoleHelper`

Provides:

- Colored console output
- Yes/no confirmations
- User-friendly terminal formatting

---

# `SqlDatabaseHelper`

Provides:

- Database creation
- SQL execution helpers

---

# `StorageAccountHelper`

Provides:

- Storage naming logic
- Key retrieval helpers

---

# Azure Resource Strategy

## Source Resource Group

Contains:

- Golden VM
- Gallery resources
- Snapshots

---

## Target Resource Group

Contains attendee-specific resources.

---

# Regional Distribution Strategy

The application supports multi-region attendee deployment.

## Benefits

- Improved VM quota scaling
- Reduced regional bottlenecks
- Better workshop scalability
- Geographic resilience

---

# Concurrency Design

The provisioning engine uses asynchronous parallel execution.

## Benefits

- Faster attendee provisioning
- Better Azure API utilization
- Reduced workshop preparation time

## Risk Mitigation

The application intentionally limits concurrency:

```csharp
MaxDop = 10
```

to reduce:

- Azure throttling
- HTTP 429 responses
- Resource contention

---

# Security Considerations

## Authentication

Azure authentication uses `VisualStudioCredential` from Azure Identity. The same credential is retained as a `TokenCredential` in `Context` and reused for authenticated Bastion REST operations. Workshop attendees authenticate to their VM using Windows credentials, not the instructor's Azure identity.

## Remote Access

Treat Shareable Links as private connection information. Send links and VM credentials only to the intended attendee and never commit them to source control. Bastion is an additional connection method; enabling it does not remove or restrict the original public RDP endpoint.

---

## Secrets

Sensitive values should be stored in:

- User secrets
- Environment variables
- Secure configuration systems

Avoid committing secrets into source control.

---

## Trusted Launch

Gallery images enable:

```text
TrustedLaunch
```

improving VM security posture.

---

# File Inventory

| File | Purpose |
|---|---|
| `Program.cs` | Main application loop |
| `Context.cs` | Runtime context |
| `AppConfig.cs` | Configuration model |
| `AttendeeInfo.cs` | Attendee metadata |
| `Attendees.csv` | Input attendee list |
| `AttendeeResources.csv` | Generated attendee resources |
| `Managers/*.cs` | Orchestration logic |
| `Helpers/*.cs` | Utility logic |
| `Managers/BastionManager.cs` | On-demand Bastion command orchestration |
| `Helpers/BastionHelper.cs` | Bastion provisioning, Shareable Links and cleanup |

---

# Build Requirements

## Required Software

- .NET 9 SDK
- Visual Studio with Azure Service Authentication configured
- Azure subscription access

---

## Azure Permissions

The executing identity requires rights to:

- Create VMs
- Create snapshots
- Create Compute Gallery images
- Create networking resources, including Bastion hosts, subnets and public IPs
- Retrieve and create Bastion Shareable Links
- Delete attendee resources and their dependencies
- Create SQL resources
- Create Event Hubs
- Create Storage Accounts

---

# Running the Application

## Authenticate

Sign in to Visual Studio with the Azure account that has the required subscription permissions. Verify the resolved subscription and source/target resource groups before running provisioning or deletion commands.

---

## Build

```bash
dotnet build
```

---

## Run

```bash
dotnet run
```

Alternatively, start from Visual Studio using **Ctrl+F5** (Start Without Debugging), which is recommended for Bastion provisioning because of the [SDK debugger issue](#visual-studio-debugger--azure-sdk-issue).

---

# Operational Recommendations

## Before Workshop

- Validate Azure quotas
- Verify gallery replication
- Test email delivery
- Test attendee VM login
- Confirm regional capacity and regional access eligibility
- Recommend personal laptops and test native RDP access in advance

---

## During Workshop

- Monitor Azure quotas
- Monitor VM provisioning
- Validate attendee connectivity
- Use `B <attendee name>` for browser-based access when native RDP is unavailable and organizational security policies permit it
- Run Bastion provisioning in a separate application instance as needed, and share the resulting URL privately

---

## After Workshop

- Export attendee inventory
- Archive logs
- Delete attendee resources using `D`, including any Bastion deployments
- Refresh the target resource group in the Azure portal with all filters cleared and confirm zero remaining resources
- Remove temporary snapshots/images when they are no longer needed

---

# Notable Design Strengths

## Strong Separation of Concerns

The solution cleanly separates:

- Orchestration
- Azure operations
- UI
- Configuration
- Utility helpers

---

## Scalable Provisioning

The region-balancing model allows scaling to larger workshops.

---

## Reusable Infrastructure

The Compute Gallery strategy avoids rebuilding attendee VMs individually.

---

## Automation-Friendly

The architecture is highly automatable and suitable for:

- Training events
- Hackathons
- Labs
- Certification workshops
- Internal enablement programs

---

# Conclusion

`WorkshopLabManager` is a sophisticated Azure workshop automation platform that significantly reduces the operational overhead of provisioning personalized lab environments.

The application combines:

- Azure Compute Gallery publishing
- Parallelized infrastructure provisioning
- Multi-region VM scaling
- Cost-conscious, on-demand Azure Bastion connectivity
- Automated attendee communications
- Resource lifecycle management

into a cohesive and production-oriented workshop operations toolkit.
