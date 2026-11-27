# Database Design — Internal IT Help Desk & Ticket Management System

**Author:** Kishan Chauhan  
**Database Engine:** Microsoft SQL Server 2022 (Relational Data) + Redis 7 (Ephemeral Access-Token Revocation)  
**ORM:** Entity Framework Core (.NET 10 / `Microsoft.EntityFrameworkCore.SqlServer`)  

---

## 1. Design Overview & Storage Split

This database design aligns with the 8-phase IT Help Desk scope (Auth & RBAC, Admin & System Config, Department-scoped Ticket Raising & Attachments, Reporting Head Approval Gatekeeper, Priority + FIFO Auto-Assignment with Agent Capacity Limits, Ticket Lifecycle Handling with Notes & Audit Timeline, and Role-Based Dashboards), while keeping **SLA tracking (`SlaPolicies`, `TicketSlaTrackings`)** cleanly deferred for a future phase.

| Store | Responsibility | Data Stored |
| :--- | :--- | :--- |
| **SQL Server 2022** | Durable relational state | `Departments`, `Users`, `RefreshTokens`, `SystemConfigs`, `Tickets`, `TicketAttachments`, `TicketComments`, `TicketHistories` |
| **Redis 7** | Ephemeral high-speed auth checks (auto-expiring via TTL) | Revoked access token `jti` keys (`revoked:jti:{jti}`), optional per-user `user:{userId}:valid_after` timestamp |
| **Docker Volume** (`/app/uploads`) | Binary file storage | Uploaded screenshots and supporting documents (referenced by `TicketAttachments`) |

> **Future Extension Note:** SLA management (`SlaPolicies` and 1:1 `TicketSlaTrackings`) is intentionally deferred for now and can be added later without altering existing tables (see [Section 9](#9-future-extension--sla-tracking-deferred)).

---

## 2. Entity Relationship Diagram

```mermaid
erDiagram
    Departments ||--o{ Users : "belongs to"
    Departments ||--o{ Tickets : "scoped to"

    Users ||--o{ RefreshTokens : "owns sessions"
    Users ||--o{ SystemConfigs : "updates"
    Users ||--o{ Tickets : "raises (CreatedById)"
    Users ||--o{ Tickets : "approves/rejects (ApprovedById)"
    Users ||--o{ Tickets : "assigned to (AssignedToId)"
    Users ||--o{ TicketAttachments : "uploads"
    Users ||--o{ TicketComments : "writes"
    Users ||--o{ TicketHistories : "performs"

    Tickets ||--o{ TicketAttachments : "has"
    Tickets ||--o{ TicketComments : "has"
    Tickets ||--o{ TicketHistories : "logs timeline"

    Departments {
        int Id PK
        nvarchar Name UK
        varchar Code UK
        bit IsActive
        datetime2 CreatedAt
        datetime2 UpdatedAt
    }

    Users {
        uniqueidentifier Id PK
        nvarchar FullName
        nvarchar Email UK
        nvarchar PasswordHash
        int Role
        int DepartmentId FK
        bit IsActive
        bit IsAvailable
        datetime2 CreatedAt
        datetime2 UpdatedAt
    }

    RefreshTokens {
        uniqueidentifier Id PK
        uniqueidentifier UserId FK
        varchar TokenHash UK
        uniqueidentifier TokenFamilyId
        datetime2 ExpiresAt
        datetime2 CreatedAt
        datetime2 RevokedAt
        varchar ReplacedByTokenHash
        nvarchar RevokedReason
    }

    SystemConfigs {
        varchar Key PK
        nvarchar Value
        nvarchar Description
        uniqueidentifier UpdatedById FK
        datetime2 UpdatedAt
    }

    Tickets {
        int Id PK
        varchar TicketCode UK
        nvarchar Title
        nvarchar Description
        int Category
        int Priority
        int Status
        int DepartmentId FK
        uniqueidentifier CreatedById FK
        int ApprovalStatus
        uniqueidentifier ApprovedById FK
        datetime2 ApprovedAt
        nvarchar ApprovalRemarks
        uniqueidentifier AssignedToId FK
        datetime2 AssignedAt
        datetime2 StartedAt
        datetime2 ResolvedAt
        datetime2 ClosedAt
        datetime2 ReopenedAt
        int ReopenCount
        datetime2 CreatedAt
        datetime2 UpdatedAt
        rowversion RowVersion
    }

    TicketAttachments {
        int Id PK
        int TicketId FK
        uniqueidentifier UploadedById FK
        nvarchar OriginalFileName
        varchar StoredFileName
        varchar ContentType
        bigint FileSizeBytes
        nvarchar StoragePath
        datetime2 UploadedAt
    }

    TicketComments {
        int Id PK
        int TicketId FK
        uniqueidentifier AuthorId FK
        nvarchar Content
        bit IsInternal
        datetime2 CreatedAt
        datetime2 UpdatedAt
    }

    TicketHistories {
        int Id PK
        int TicketId FK
        uniqueidentifier ActorId FK
        int EventType
        int FromStatus
        int ToStatus
        uniqueidentifier AssignedToId FK
        nvarchar Details
        datetime2 CreatedAt
    }
```

---

## 3. Domain Enums (Stored as `int` in SQL Server)

### `UserRole`
| Value | Name | Permissions Summary |
| :---: | :--- | :--- |
| `1` | `Employee` | Raise department tickets, upload attachments, view own tickets, add public comments, close resolved tickets, reopen if issue returns |
| `2` | `Support` | Toggle availability (`IsAvailable`), view & work on auto-assigned tickets, change status (`InProgress`, `Resolved`), add public comments & internal notes |
| `3` | `ReportingHead` | View department ticket queue, approve or reject team tickets with remarks (gatekeeper before auto-assign), track department tickets & approvals |
| `4` | `Admin` | Full visibility across all tickets and metrics, user CRUD & role/department assignment, configure `SystemConfigs` (e.g., max active ticket limit) |

### `TicketCategory`
| Value | Name |
| :---: | :--- |
| `1` | `Hardware` |
| `2` | `Software` |
| `3` | `Network` |
| `4` | `Access` |

### `TicketPriority`
*(Ordered numerically ascending so the auto-assignment engine sorts `ORDER BY Priority DESC` — `Critical` first, `Low` last.)*

| Value | Name | Definition |
| :---: | :--- | :--- |
| `1` | `Low` | Minor issues that do not interrupt work |
| `2` | `Medium` | Issues that affect productivity but have workarounds |
| `3` | `High` | Issues that significantly interrupt an employee's work |
| `4` | `Critical` | Major issues affecting multiple employees or essential business operations |

### `TicketStatus`
| Value | Name | Meaning |
| :---: | :--- | :--- |
| `1` | `Open` | Newly raised (awaiting Reporting Head approval, or approved and queued awaiting an available Support member) |
| `2` | `Assigned` | Automatically assigned to an available Support member |
| `3` | `InProgress` | Support member has started working on the ticket |
| `4` | `Resolved` | Support member resolved the issue (frees 1 active capacity slot) |
| `5` | `Reopened` | Issue returned after `Resolved`/`Closed`; re-enters active handling / auto-assign queue |
| `6` | `Closed` | Final closed state (after resolution confirmation or Reporting Head rejection) |

### `ApprovalStatus`
*(Separates department gatekeeper review from `TicketStatus` so `TicketStatus` strictly preserves the 6 core lifecycle statuses.)*

| Value | Name | Meaning |
| :---: | :--- | :--- |
| `1` | `Pending` | Initial state when raised by an Employee; visible in Reporting Head's department approval queue |
| `2` | `Approved` | Approved by Reporting Head; eligible for Auto-Assign pool |
| `3` | `Rejected` | Rejected by Reporting Head with remarks; does not enter Auto-Assign pool (`Status` moves to `Closed`) |

### `TicketHistoryEvent`
| Value | Name |
| :---: | :--- |
| `1` | `Created` |
| `2` | `Approved` |
| `3` | `Rejected` |
| `4` | `AutoAssigned` |
| `5` | `StatusChanged` |
| `6` | `Resolved` |
| `7` | `Closed` |
| `8` | `Reopened` |
| `9` | `CommentAdded` |
| `10` | `AttachmentAdded` |

---

## 4. SQL Server Table Definitions

> **Timestamp Convention:** All `datetime2` columns store **UTC** timestamps (`DateTime.UtcNow`).  
> **Cascade Rule Note:** SQL Server rejects multiple cascade or `SET NULL` paths from `Users` and `Departments`. Because `Users` and `Departments` support soft deactivation (`IsActive = 0`), keep FKs from `Tickets`, `TicketAttachments`, `TicketComments`, `TicketHistories`, `SystemConfigs`, and `Users.DepartmentId` as `NO ACTION` (`DeleteBehavior.Restrict` in EF Core).

### 4.1 `Departments` *(Phase 1 & 2)*
Organizational departments used to scope employee ticket submission and Reporting Head approval queues.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `int` | `PK`, `IDENTITY(1,1)` | Department identifier |
| `Name` | `nvarchar(100)` | `NOT NULL`, `UNIQUE` | e.g., `Engineering`, `Finance`, `Human Resources` |
| `Code` | `varchar(20)` | `NOT NULL`, `UNIQUE` | Short code, e.g., `ENG`, `FIN`, `HR` |
| `IsActive` | `bit` | `NOT NULL`, default `1` | Soft deactivation flag |
| `CreatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC creation timestamp |
| `UpdatedAt` | `datetime2` | `NULL` | UTC last update timestamp |

---

### 4.2 `Users` *(Phase 1 & 2)*
Custom user table (replacing ASP.NET Core Identity's `AspNet*` tables) supporting RBAC, department scoping, and Support availability.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `uniqueidentifier` | `PK`, default `NEWSEQUENTIALID()` | Unique user identifier (sequential GUID avoids index fragmentation) |
| `FullName` | `nvarchar(100)` | `NOT NULL` | Display name |
| `Email` | `nvarchar(150)` | `NOT NULL`, `UNIQUE` | Normalized lowercase before saving/querying |
| `PasswordHash` | `nvarchar(255)` | `NOT NULL` | Hashed using `BCrypt.Net-Next` |
| `Role` | `int` | `NOT NULL`, default `1` (`Employee`) | Maps to `UserRole` (`1=Employee`, `2=Support`, `3=ReportingHead`, `4=Admin`) |
| `DepartmentId` | `int` | `NULL`, `FK -> Departments(Id)` (`NO ACTION`) | Required for `Employee` and `ReportingHead`; optional for `Admin`/`Support` |
| `IsActive` | `bit` | `NOT NULL`, default `1` | Admin soft-deactivation flag (preserves historical ticket FKs) |
| `IsAvailable` | `bit` | `NOT NULL`, default `1` | Support agent `Available (1)` / `Busy (0)` toggle for auto-assignment |
| `CreatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC creation timestamp |
| `UpdatedAt` | `datetime2` | `NULL` | UTC last update timestamp |

---

### 4.3 `RefreshTokens` *(Phase 1 / Auth & Silent Refresh)*
Stores **hashed** long-lived refresh tokens with rotation & reuse-detection support for the frontend JWT HTTP interceptor.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `uniqueidentifier` | `PK`, default `NEWSEQUENTIALID()` | Token record ID |
| `UserId` | `uniqueidentifier` | `NOT NULL`, `FK -> Users(Id)` (`CASCADE`) | Owner of the session |
| `TokenHash` | `varchar(64)` | `NOT NULL`, `UNIQUE` | SHA-256 hex hash of raw 64-byte token (never store raw token) |
| `TokenFamilyId` | `uniqueidentifier` | `NOT NULL` | Shared ID across a login session's rotation chain |
| `ExpiresAt` | `datetime2` | `NOT NULL` | e.g., `CreatedAt + 7 days` (`JWT_REFRESH_DAYS`) |
| `CreatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC creation time |
| `RevokedAt` | `datetime2` | `NULL` | Non-null once rotated, logged out, or invalidated |
| `ReplacedByTokenHash` | `varchar(64)` | `NULL` | Hash of the successor refresh token after rotation |
| `RevokedReason` | `nvarchar(100)` | `NULL` | `"Rotated"`, `"User logged out"`, `"Reuse detected"`, `"User deactivated"`, `"Logout all"` |

---

### 4.4 `SystemConfigs` *(Phase 1 & 2)*
Admin-configurable system parameters (such as the per-agent active ticket limit).

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Key` | `varchar(100)` | `PK` | Setting key name |
| `Value` | `nvarchar(255)` | `NOT NULL` | Setting value stored as string |
| `Description` | `nvarchar(300)` | `NULL` | Admin UI helper text |
| `UpdatedById` | `uniqueidentifier` | `NULL`, `FK -> Users(Id)` (`NO ACTION`) | Last Admin who updated the setting |
| `UpdatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC last update timestamp |

**Default Seed Values:**
| `Key` | `Value` | Description |
| :--- | :--- | :--- |
| `MaxActiveTicketsPerAgent` | `"3"` | Maximum concurrent active tickets (`Assigned` + `InProgress`) allowed per Support member |

---

### 4.5 `Tickets` *(Phases 3, 4, 5, 6)*
Core ticket entity covering creation, department approval gatekeeping, auto-assignment, lifecycle timestamps, and optimistic concurrency.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `int` | `PK`, `IDENTITY(1,1)` | Auto-increment internal ID |
| `TicketCode` | `varchar(20)` | `NOT NULL`, `UNIQUE` | Auto-generated display ID, e.g., `TKT-1001` (`1000 + Id`) |
| `Title` | `nvarchar(150)` | `NOT NULL` | Short issue summary |
| `Description` | `nvarchar(4000)` | `NOT NULL` | Detailed problem description |
| `Category` | `int` | `NOT NULL` | Maps to `TicketCategory` (`1..4`) |
| `Priority` | `int` | `NOT NULL`, default `2` (`Medium`) | Maps to `TicketPriority` (`1..4`) |
| `Status` | `int` | `NOT NULL`, default `1` (`Open`) | Maps to `TicketStatus` (`1..6`) |
| `DepartmentId` | `int` | `NOT NULL`, `FK -> Departments(Id)` (`NO ACTION`) | Department of the employee raising the ticket (scopes Reporting Head queue) |
| `CreatedById` | `uniqueidentifier` | `NOT NULL`, `FK -> Users(Id)` (`NO ACTION`) | Employee who raised the ticket |
| `ApprovalStatus` | `int` | `NOT NULL`, default `1` (`Pending`) | Maps to `ApprovalStatus` (`1=Pending`, `2=Approved`, `3=Rejected`) |
| `ApprovedById` | `uniqueidentifier` | `NULL`, `FK -> Users(Id)` (`NO ACTION`) | Reporting Head who approved/rejected |
| `ApprovedAt` | `datetime2` | `NULL` | UTC timestamp of approval/rejection (used for FIFO ordering in auto-assign) |
| `ApprovalRemarks` | `nvarchar(500)` | `NULL` | Remarks entered by Reporting Head on Approve/Reject |
| `AssignedToId` | `uniqueidentifier` | `NULL`, `FK -> Users(Id)` (`NO ACTION`) | Auto-assigned Support member (`NULL` while pending approval or queued) |
| `AssignedAt` | `datetime2` | `NULL` | UTC timestamp of latest auto-assignment |
| `StartedAt` | `datetime2` | `NULL` | UTC timestamp when Support first moved ticket to `InProgress` |
| `ResolvedAt` | `datetime2` | `NULL` | UTC timestamp when marked `Resolved` (cleared on `Reopened`) |
| `ClosedAt` | `datetime2` | `NULL` | UTC timestamp when marked `Closed` (cleared on `Reopened`) |
| `ReopenedAt` | `datetime2` | `NULL` | UTC timestamp of latest reopen |
| `ReopenCount` | `int` | `NOT NULL`, default `0` | Incremented each time ticket is reopened |
| `CreatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC creation time |
| `UpdatedAt` | `datetime2` | `NULL` | UTC last modification time |
| `RowVersion` | `rowversion` | `NOT NULL` | EF Core `[Timestamp]` concurrency token to prevent lost updates |

---

### 4.6 `TicketAttachments` *(Phase 3)*
Stores validated multi-file upload metadata; actual files reside on the Docker volume `/app/uploads/{TicketId}/`.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `int` | `PK`, `IDENTITY(1,1)` | Attachment ID |
| `TicketId` | `int` | `NOT NULL`, `FK -> Tickets(Id)` (`CASCADE`) | Parent ticket |
| `UploadedById` | `uniqueidentifier` | `NOT NULL`, `FK -> Users(Id)` (`NO ACTION`) | User who uploaded the file |
| `OriginalFileName` | `nvarchar(255)` | `NOT NULL` | Sanitized original filename for download header |
| `StoredFileName` | `varchar(255)` | `NOT NULL` | GUID-based filename on disk |
| `ContentType` | `varchar(100)` | `NOT NULL` | Validated MIME type (e.g., `image/png`, `application/pdf`) |
| `FileSizeBytes` | `bigint` | `NOT NULL` | Enforces max file size limit |
| `StoragePath` | `nvarchar(500)` | `NOT NULL` | Relative path inside `/app/uploads` |
| `UploadedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC upload timestamp |

---

### 4.7 `TicketComments` *(Phase 6 — Notes & Communication)*
Supports public employee–support communication and internal notes for Support, Reporting Head, and Admin.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `int` | `PK`, `IDENTITY(1,1)` | Comment ID |
| `TicketId` | `int` | `NOT NULL`, `FK -> Tickets(Id)` (`CASCADE`) | Parent ticket |
| `AuthorId` | `uniqueidentifier` | `NOT NULL`, `FK -> Users(Id)` (`NO ACTION`) | Comment author |
| `Content` | `nvarchar(3000)` | `NOT NULL` | Comment / internal note body |
| `IsInternal` | `bit` | `NOT NULL`, default `0` | `1` = hidden from `Employee` (filtered in service layer) |
| `CreatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC creation time |
| `UpdatedAt` | `datetime2` | `NULL` | UTC edit time |

---

### 4.8 `TicketHistories` *(Phase 6 — Ticket Timeline)*
Append-only audit trail rendering the ticket timeline UI across approval, auto-assignment, status transitions, and reopens.

| Column | SQL Server Type | Constraints / Default | Notes |
| :--- | :--- | :--- | :--- |
| `Id` | `int` | `PK`, `IDENTITY(1,1)` | History entry ID |
| `TicketId` | `int` | `NOT NULL`, `FK -> Tickets(Id)` (`CASCADE`) | Parent ticket |
| `ActorId` | `uniqueidentifier` | `NOT NULL`, `FK -> Users(Id)` (`NO ACTION`) | User whose action triggered the event |
| `EventType` | `int` | `NOT NULL` | Maps to `TicketHistoryEvent` (`1..10`) |
| `FromStatus` | `int` | `NULL` | Previous `TicketStatus` (if status changed) |
| `ToStatus` | `int` | `NULL` | New `TicketStatus` (if status changed) |
| `AssignedToId` | `uniqueidentifier` | `NULL`, `FK -> Users(Id)` (`NO ACTION`) | Support agent assigned on `AutoAssigned` event |
| `Details` | `nvarchar(500)` | `NULL` | Remarks or system note (e.g., `"Auto-assigned (load 2/3)"`) |
| `CreatedAt` | `datetime2` | `NOT NULL`, default `SYSUTCDATETIME()` | UTC event timestamp |

---

## 5. Redis Key Design (Server-Side Access Token Revocation)

Redis is **not** used as a primary database — only for fast, auto-expiring JWT access-token revocation checks:

| Key Pattern | Value | TTL | Purpose |
| :--- | :--- | :--- | :--- |
| `revoked:jti:{jti}` | `"1"` | Remaining lifetime of the JWT (`exp - utcnow`, max `JWT_ACCESS_MINUTES`) | Immediately invalidates a logged-out access token on every `[Authorize]` request |
| `user:{userId}:valid_after` | Unix epoch seconds | Access/Refresh token max lifetime (`JWT_REFRESH_DAYS`) | *(Optional)* Instant mass revocation for "Logout all devices", password reset, or admin user deactivation |

---

## 6. SQL Server Indexes

Define these indexes in `AppDbContext.OnModelCreating` (using `.HasFilter(...)` for filtered indexes):

| Table | Index | Type / Filter | Supports |
| :--- | :--- | :--- | :--- |
| `Departments` | `(Name)` | `UNIQUE` | Preventing duplicate department names |
| `Departments` | `(Code)` | `UNIQUE` | Short code lookup |
| `Users` | `(Email)` | `UNIQUE` | Login & duplicate registration checks |
| `Users` | `(Role, IsActive, IsAvailable)` | Standard | Selecting active, available Support members in Auto-Assign |
| `Users` | `(DepartmentId, Role, IsActive)` | Standard | Department user lists & Reporting Head lookup |
| `RefreshTokens` | `(TokenHash)` | `UNIQUE` | Fast lookup on `POST /api/auth/refresh` |
| `RefreshTokens` | `(UserId)` | Filtered: `WHERE [RevokedAt] IS NULL` | Fast active-session lookup & "logout all" |
| `Tickets` | `(TicketCode)` | `UNIQUE` | Lookup by human-readable code (`TKT-1001`) |
| `Tickets` | `(CreatedById, CreatedAt DESC)` | Composite | `GET /tickets/my` & Employee dashboard |
| `Tickets` | `(DepartmentId, ApprovalStatus, CreatedAt ASC)` | Composite | `GET /tickets/department` & Reporting Head dashboard |
| `Tickets` | `(ApprovalStatus, Priority DESC, ApprovedAt ASC)` | Filtered: `WHERE [AssignedToId] IS NULL AND [Status] IN (1, 5)` | Auto-Assign queue ordering (`Critical -> Low`, then FIFO) |
| `Tickets` | `(AssignedToId, Status)` | Composite | `GET /tickets/assigned`, Support dashboard, & active load count (`Status IN (2, 3)`) |
| `Tickets` | `(Status, Priority DESC, CreatedAt DESC)` | Composite | Admin/Manager `GET /tickets` & Admin dashboard |
| `Tickets` | `(Category)` | Standard | Dashboard category breakdown |
| `TicketAttachments` | `(TicketId)` | Standard | Loading attachments per ticket |
| `TicketComments` | `(TicketId, CreatedAt ASC)` | Composite | Loading comment/note thread per ticket |
| `TicketHistories` | `(TicketId, CreatedAt ASC)` | Composite | Rendering chronological ticket timeline |

---

## 7. Auth, Silent Refresh & Server-Side Logout Data Flow

1. **Login (`POST /api/auth/login`):**
   - Validate email + BCrypt password hash + `Users.IsActive == true`.
   - Mint **Access Token** (`JWT_ACCESS_MINUTES`, e.g., 30 min) containing `sub` (`UserId`), `email`, `name`, `role`, `deptId`, `iat`, and unique `jti` (`Guid`).
   - Mint **Refresh Token** (64 random bytes), store SHA-256 hash in `RefreshTokens` with a new `TokenFamilyId` and `ExpiresAt = UtcNow + JWT_REFRESH_DAYS`.
   - Return Access Token + Refresh Token (or set Refresh Token in `HttpOnly`, `Secure`, `SameSite=Strict` cookie).

2. **Protected Request (`[Authorize]`):**
   - Validate JWT signature & `exp`.
   - Check Redis: if `EXISTS revoked:jti:{jti}` (or `iat < user:{userId}:valid_after`), reject with `401 Unauthorized`.

3. **Silent Refresh (`POST /api/auth/refresh`) — triggered by Frontend HTTP Interceptor:**
   - Client catches `401` using a **single-flight lock** (so concurrent 401s trigger only one `/refresh` call).
   - Server hashes incoming Refresh Token and queries `RefreshTokens` (with `User`).
   - **Reuse Detection:** If `RevokedAt != null`, an already-rotated token was replayed → revoke **all** active tokens sharing that `TokenFamilyId` (`RevokedReason = "Reuse detected"`) and return `401`.
   - If valid & not expired & `User.IsActive == true`: mark current token `RevokedAt = UtcNow`, insert successor `RefreshToken` (same `TokenFamilyId`), link `ReplacedByTokenHash`, and issue a fresh Access Token + Refresh Token.

4. **Server-Side Logout (`POST /api/auth/logout`):**
   - Read `jti` and `exp` from current Access Token → write `revoked:jti:{jti}` to Redis with `TTL = exp - UtcNow`.
   - Hash incoming Refresh Token → set `RevokedAt = UtcNow`, `RevokedReason = "User logged out"` in `RefreshTokens`.
   - Both tokens are immediately unusable.

---

## 8. Lifecycle, Approval & Atomic Auto-Assignment Rules

### 8.1 Ticket State Machine & Lifecycle Timestamps
All status updates, lifecycle timestamps, and `TicketHistories` inserts execute inside the **same `SaveChangesAsync()` transaction**:

| Event | `ApprovalStatus` | `Tickets.Status` | Timestamp & Field Updates | Triggers Auto-Assign? |
| :--- | :--- | :--- | :--- | :--- |
| **Employee Raises Ticket** | `Pending` (`1`) | `Open` (`1`) | Set `DepartmentId` from creator; `CreatedAt = UtcNow`; log `Created` | No (gated by approval) |
| **Reporting Head Approves** | `Approved` (`2`) | `Open` (`1`) | Set `ApprovedById`, `ApprovedAt = UtcNow`, `ApprovalRemarks`; log `Approved` | **Yes** |
| **Reporting Head Rejects** | `Rejected` (`3`) | `Closed` (`6`) | Set `ApprovedById`, `ApprovedAt = UtcNow`, `ApprovalRemarks`, `ClosedAt = UtcNow`; log `Rejected` | No |
| **Auto-Assign Matches Agent** | `Approved` (`2`) | `Assigned` (`2`) | Set `AssignedToId`, `AssignedAt = UtcNow`; log `AutoAssigned` | — |
| **Support Starts Work** | `Approved` (`2`) | `InProgress` (`3`) | Set `StartedAt = COALESCE(StartedAt, UtcNow)`; log `StatusChanged` | No |
| **Support Resolves** | `Approved` (`2`) | `Resolved` (`4`) | Set `ResolvedAt = UtcNow`; log `Resolved` | **Yes** (agent freed 1 slot) |
| **Ticket Closed** | `Approved` (`2`) | `Closed` (`6`) | Set `ClosedAt = UtcNow`; log `Closed` | **Yes** (if previously `Assigned`/`InProgress`) |
| **Ticket Reopened** | `Approved` (`2`) | `Reopened` (`5`) | Set `ReopenedAt = UtcNow`, `ReopenCount += 1`, clear `ResolvedAt`, `ClosedAt`, `AssignedToId = NULL`; log `Reopened` | **Yes** |
| **Support Toggles Available** | — | — | Set `Users.IsAvailable = 1` | **Yes** |

### 8.2 Atomic Auto-Assignment & Concurrency Control
To satisfy **Phase 5 (Atomic DB Lock)** and **Phase 8 (Simultaneous Resolve Concurrency Tests)** without overshooting `MaxActiveTicketsPerAgent`:

1. **Read capacity config:** Fetch `MaxActiveTicketsPerAgent` from `SystemConfigs` (default `3`).
2. **Acquire pessimistic lock inside `BEGIN TRANSACTION`:**
   - Lock eligible queued tickets (`ApprovalStatus = Approved AND AssignedToId IS NULL AND Status IN (Open, Reopened)`) ordered by:
     `ORDER BY Priority DESC, COALESCE(ReopenedAt, ApprovedAt, CreatedAt) ASC` *(Critical → Low, then FIFO)*.
   - Lock candidate Support users (`Role = Support AND IsActive = 1 AND IsAvailable = 1`) using SQL Server row/update locks (`WITH (UPDLOCK, ROWLOCK)`) so two concurrent transactions (e.g., simultaneous resolves or approvals) serialize cleanly on agent capacity checks.
3. **Compute active load per agent:**
   - `ActiveCount = COUNT(*) FROM Tickets WHERE AssignedToId = @AgentId AND Status IN (2, 3)` (`Assigned`, `InProgress`).
   - Prefer the available agent with the **lowest `ActiveCount`** where `ActiveCount < MaxLimit` (tie-break by `CreatedAt` or `Id` for even distribution).
4. **Assign & Commit:**
   - Update `Tickets` (`AssignedToId`, `AssignedAt = UtcNow`, `Status = Assigned`) and insert a `TicketHistories` row (`AutoAssigned`).
   - If no Support member is available or all are at `MaxLimit`, the ticket remains `AssignedToId = NULL` (displayed as `"Queued / Awaiting Agent"`) until a Support member resolves/closes a ticket or toggles `IsAvailable = 1`.

---

## 9. Future Extension — SLA Tracking (Deferred)

When SLA tracking is added in a later milestone, introduce two standalone tables without modifying `Tickets` or existing tables:

- **`SlaPolicies`:** `Id (PK)`, `Priority (UK)`, `ResponseTimeMinutes`, `ResolutionTimeMinutes`, `WarningThresholdPercent`, `IsActive`, `UpdatedAt`.
- **`TicketSlaTrackings`:** `TicketId (PK, FK -> Tickets(Id) CASCADE)` (1:1 shared PK), `SlaPolicyId (FK)`, `FirstRespondedAt`, `ResponseDueAt`, `ResolutionDueAt`, `IsResponseBreached`, `IsResolutionBreached`, `IsEscalated`, `EscalatedAt`.
- Existing `AssignedAt`, `ResolvedAt`, `ClosedAt`, `ReopenedAt`, and `ReopenCount` columns on `Tickets` already capture core lifecycle timestamps and can feed directly into SLA calculations.
