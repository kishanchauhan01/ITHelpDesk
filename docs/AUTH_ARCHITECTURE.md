# Authentication Architecture, User Stories & 10M-Scale System Design

This document explains **why** our authentication system combines **JWT Access Tokens + SQL Server Refresh Tokens + Redis**, tells the complete story from a **user and security perspective**, and analyzes how the system behaves at **10 million (10M) users** scale.

---

## 1. Quick Answer (For Technical Reviews / Interviews)

> **Why do we use Redis if we already have JWT and SQL Server?**
>
> 1. **JWTs are stateless, so you cannot "un-sign" one when a user logs out.** Without a server-side check, a logged-out Access Token remains valid until it expires (up to 30 minutes).
> 2. **Every protected API request checks revocation.** Checking SQL Server on *every single API call* would hammer the relational database with tens of thousands of extra `SELECT` queries per second.
> 3. **Redis acts as a tiny, ultra-fast, auto-expiring blacklist** (`revoked:jti:{jti}`). It only stores tokens that were **explicitly logged out before their 30-minute expiry**, answers in sub-millisecond memory lookups (`O(1)`), and automatically deletes expired keys via **TTL** with zero manual cleanup.

### Comparison of Approaches

| Approach | Instant Logout? | DB Load on Every API Call | Scales to 10M Users? |
| :--- | :--- | :--- | :--- |
| **JWT Only (no blacklist)** | No (logged-out/stolen token works until expiry) | Zero | Yes, but insecure logout |
| **Session ID in SQL Server** | Yes | **High** (1 SQL query per API request) | Bottlenecks SQL Server fast |
| **Short-Lived JWT + Refresh Token (SQL) + JTI Blacklist (Redis)** *(Ours)* | **Yes (instant)** | **Zero SQL queries** on normal API calls; **O(1) Redis check** | **Yes** |

---

## 2. User Story Perspective (The Complete Real-World Journey)

### Mental Model: The Office Building Analogy
Imagine a secure corporate office building:
- **Access Token (JWT, 30 min)** = **A paper day-pass badge** printed at reception with your name, role, and an expiration time stamped on it. Every security guard (API server) can verify the stamp without calling HQ — **fast and stateless**.
- **Refresh Token (7 days)** = **Your registered employee ID card** kept in the HQ vault (SQL Server). You only pull it out at reception every 30 minutes to print a fresh paper badge.
- **Redis Blacklist (`revoked:jti:{jti}`)** = **A live digital "Cancelled Badges" board** right next to every security guard. If someone returns their badge early (clicks **Logout**) at 10:05 AM when the badge doesn't expire until 10:30 AM, reception puts that badge number on the board for **25 minutes**. At 10:30 AM, the badge naturally expires, so the board automatically wipes that number off.

---

### Story 1: Logging In at the Start of the Shift (`POST /api/auth/login`)
> **As an Employee**, I want to log in once with my email and password so that I can raise and track IT tickets throughout my shift without re-typing my password on every screen.

- **Real-World Scenario:**
  At 9:00 AM, Priya opens the IT Help Desk portal on her work laptop, enters her email and password, and clicks **Sign In**.
- **What Happens Behind the Scenes:**
  1. The server looks up Priya in SQL Server, checks her BCrypt password hash, and confirms her account is active (`IsActive = true`).
  2. The server generates **two separate credentials**:
     - **Access Token (JWT, valid for 30 minutes):** Contains her identity (`sub`), `role` (`Employee`), `deptId`, and a unique badge ID (`jti`).
     - **Refresh Token (opaque random string, valid for 7 days):** A high-entropy 64-byte secret. The server sends the raw token to Priya's client, but stores only its **SHA-256 hash** in SQL Server (`RefreshTokens`), tagged with a brand-new **`TokenFamilyId`** representing this specific laptop login session.
- **Why This Matters:**
  - For the next 30 minutes, every time Priya opens a ticket list, uploads a screenshot, or adds a comment, the API verifies her JWT signature and checks Redis in `< 1 ms` — **SQL Server never gets queried just to figure out who she is**.

---

### Story 2: Working Uninterrupted Past 30 Minutes — Silent Refresh (`POST /api/auth/refresh`)
> **As a Support Engineer**, I am actively investigating a critical ticket and writing notes for 45 minutes. I shouldn't suddenly lose my unsaved work or get kicked to the login page when my 30-minute Access Token expires.

- **Real-World Scenario:**
  At 9:31 AM (31 minutes after login), Priya clicks **Submit Comment**, or switches to a dashboard page that fires 5 API requests in parallel (`GET /tickets`, `GET /notifications`, `GET /departments`, etc.).
- **What Happens Behind the Scenes:**
  1. Her Access Token is now expired (`ClockSkew = Zero`), so the API responds with **`401 Unauthorized`**.
  2. **The user never sees an error.** Her browser's HTTP interceptor catches the `401` silently:
     - **Single-Flight Lock:** Because 5 dashboard calls failed at the same millisecond, the interceptor holds a single promise/lock so it sends **only ONE** `POST /api/auth/refresh` request (instead of 5 racing refresh calls) and queues the other 4 requests to wait.
  3. The server hashes the incoming Refresh Token, finds it in SQL Server (`RefreshTokens` joined with `Users`), verifies it isn't expired or revoked, and checks that Priya is still `IsActive = true`.
  4. **Token Rotation:** The server marks the old Refresh Token as `RevokedReason = "Rotated"`, inserts a **new** Refresh Token in the same `TokenFamilyId`, and mints a fresh 30-minute JWT Access Token (embedding her **latest** `Role` and `DepartmentId` from SQL Server).
  5. The interceptor updates the stored tokens and automatically retries all 5 waiting API calls — Priya's page loads seamlessly.
- **What Would Break Without This Design:**
  - **Without short-lived Access Tokens + `/refresh`:** If you made JWTs last 7 days directly to avoid interrupting users, a stolen JWT could not be rotated and any Admin role change/deactivation would take up to 7 days to reflect in JWT claims.
  - **Without the Single-Flight Lock:** Parallel `401`s would send duplicate `/refresh` requests with the same token — the 1st would succeed and the 2nd would falsely trigger **reuse detection** and kill the user's own session!

---

### Story 3: Clicking Logout on a Shared Office PC (`POST /api/auth/logout`) — *Why Redis Matters*
> **As an Employee**, when I use the Help Desk on a shared lab/kiosk computer and click **Logout**, I expect my session to end **immediately** so the next person at that desk cannot access or modify my tickets.

- **Real-World Scenario:**
  At 10:05 AM (only 5 minutes after getting a fresh 30-minute Access Token), Priya finishes on a shared office PC and clicks **Logout**. Suppose a malicious coworker had opened DevTools or intercepted the `Authorization: Bearer ...` header 2 minutes earlier.
- **What Happens Without Redis (The Security Gap):**
  - If logout only cleared browser storage -> the coworker who copied the `Bearer` token still has it.
  - If logout only revoked the **Refresh Token** in SQL Server -> the coworker's stolen **Access Token** still has a valid signature and 25 minutes left before `exp`, so the API would **keep letting them read/edit tickets until 10:30 AM**!
- **What Happens With Redis (Our Solution):**
  1. `POST /api/auth/logout` revokes the Refresh Token in SQL Server (`RevokedAt = UtcNow`, `RevokedReason = "User logout"`).
  2. At the same time, the server reads the current Access Token's `jti` and `exp`, and writes **one tiny key** to Redis:
     - Key: `revoked:jti:{jti}`
     - Value: `"1"`
     - TTL: `25 minutes` (only the remaining lifetime until `exp`)
  3. At 10:06 AM, when the coworker replays that copied Access Token, `OnTokenValidated` checks Redis (`EXISTS revoked:jti:{jti}` -> `1`) and rejects the request with **`401 Unauthorized`**.
  4. At 10:30 AM, the JWT would fail signature/expiry validation on its own anyway — and right on schedule, Redis automatically expires and deletes `revoked:jti:{jti}`!

---

### Story 4: Multi-Device Sessions & Stolen Refresh Token Detection (`TokenFamilyId`)
> **As an Employee**, I want to stay logged in on both my **Work Laptop** and my **Mobile Phone**.  
> **As a Security System**, if someone steals a Refresh Token from my laptop, I want to shut down the attacker immediately **without** logging me out of my phone.

- **Real-World Scenario:**
  Priya is logged in on two devices:
  - **Laptop (`TokenFamilyId = Family A`):** Currently holds Refresh Token `A1`.
  - **Phone (`TokenFamilyId = Family B`):** Currently holds Refresh Token `B1`.
  An attacker steals a copy of `A1` from the laptop. Look at **both** possible timelines:

  - **Case 1 — Priya refreshes first (`A1 -> A2`), then Attacker replays `A1`:**
    1. Priya's laptop rotates `A1` into `A2` (`A1` is marked `RevokedReason = "Rotated"`, `A2` is active).
    2. Later, the attacker sends stolen `A1` to `/api/auth/refresh`.
    3. The server sees `A1.RevokedAt != null`! That means a previously rotated token was replayed.
    4. The server immediately revokes **every active token in `Family A`** (killing `A2` too) with `RevokedReason = "Token reuse detected"` and returns `401`.

  - **Case 2 — Attacker refreshes first (`A1 -> A2`), then Priya's laptop tries `A1`:** *(Why `TokenFamilyId` is critical!)*
    1. Before Priya notices, the attacker calls `/refresh` with `A1`. The server sees `A1` is valid, rotates it, and hands the **live token `A2` to the attacker**!
    2. Minutes later, Priya's laptop tries to refresh with its old `A1`.
    3. The server sees `A1.RevokedAt != null`. **The server cannot tell whether the caller is the victim or the attacker — it only knows `A2` could be in an attacker's hands.**
    4. Because we revoke the **entire `Family A`**, `A2` is killed immediately! The attacker is locked out, Priya sees a safe *"Please log in again"* prompt on her laptop, and **her Phone (`Family B` / `B1`) stays completely unaffected**.

---

### Story 5: Admin Deactivates an Employee Who Left the Company
> **As an IT Admin**, when an employee resigns or their account is compromised, I deactivate their account (`IsActive = false`) and expect them to lose access across the system.

- **What Happens:**
  1. The moment `IsActive` becomes `false`, any `/api/auth/login` or `/api/auth/refresh` attempt immediately fails with `403 Forbidden` (and Admin deactivation revokes their active `RefreshTokens` in SQL Server).
  2. For instant termination of even **already-issued 30-minute Access Tokens** across all devices, a single Redis key (`user:{userId}:valid_after`) invalidates every JWT issued before that timestamp in `O(1)` without needing to know individual `jti`s.

---

## 3. System Design Analysis: 10 Million (10M) Users Scale

> **The Question:** *"Assume we have **10M total users**, and **most of them are logged out**. What load hits `/refresh`, `/logout`, SQL Server, and Redis?"*

### 3.1 Crucial Insight: Redis Does NOT Store All 10M Users (Nor All Logged-Out Users!)

A common misconception is thinking Redis stores every logged-out user forever. **It does not.**

1. A user who logged out **yesterday** or **1 hour ago** has **0 bytes in Redis**, because their `revoked:jti:{jti}` key already expired after at most `30 minutes` (`TTL = exp - UtcNow`).
2. A user who is **currently logged out / idle** generates **0 RPS** on `/refresh` and **0 RPS** on `/logout`.
3. Redis **only** holds access tokens that meet **both** conditions at the same time:
   - The user explicitly clicked **Logout** (didn't just close the browser and let the token expire), **AND**
   - Their Access Token has **not yet reached its 30-minute `exp`**.

---

### 3.2 Concrete Traffic & Memory Numbers at 10M Users

Assume **10,000,000 total registered users**, where **most (~8M–9M) are logged out / inactive**, leaving:
- **Daily Active Users (DAU):** `1,500,000` (1.5M users log in/use the app on a given day)
- **Peak Concurrent Active Users:** `300,000` (300k users actively browsing at peak hour)
- **Access Token TTL:** `30 minutes` (`1,800 seconds`)
- **Refresh Token TTL:** `7 days`

#### A. Load from the ~8.5M–9M Logged-Out Users
| Component | Load from Logged-Out Users | Why |
| :--- | :--- | :--- |
| **`/api/auth/refresh`** | **~0 RPS** | Logged-out users aren't making authenticated calls or silently refreshing. |
| **`/api/auth/logout`** | **~0 RPS** | Already logged out. |
| **Redis Memory** | **~0 MB** | Any `revoked:jti:{jti}` written when they logged out auto-expired within `<= 30 minutes`. |
| **SQL `RefreshTokens`** | **Minimal index impact** | Their old rows have `RevokedAt IS NOT NULL` or are expired; our filtered index `WHERE [RevokedAt] IS NULL` excludes them, and periodic batch purges delete expired rows. |

#### B. Load on `/api/auth/refresh` (Driven Only by Active Users)
- With **300,000 concurrent active users** and a **30-minute** Access Token lifetime, each active user calls `/refresh` once every `1,800 seconds`:
  $$\text{Refresh RPS} = \frac{300{,}000}{1{,}800\text{ s}} \approx \mathbf{167\text{ RPS}}$$
- Even in a heavy burst where **2,000,000 users** are simultaneously active:
  $$\text{Peak Refresh RPS} = \frac{2{,}000{,}000}{1{,}800\text{ s}} \approx \mathbf{1{,}111\text{ RPS}}$$
- **Why frontend single-flight locking matters:** If a dashboard loads 6 API calls right as the Access Token expires, all 6 get `401`. Without a lock, the frontend sends 6 `/refresh` requests (causing 5 false "reuse detected" errors!). With a single-flight lock, it sends **only 1 `/refresh` request**.
- **SQL Server handling:** Every `/refresh` executes an indexed point lookup on `UNIQUE (TokenHash)` + 1 `UPDATE` + 1 `INSERT` (microseconds–few milliseconds). `~167–1,111 RPS` is well within a standard SQL Server instance's capacity (especially with read/write separation or connection pooling).

#### C. Load on `/api/auth/logout` and Redis Memory (Worst-Case & Normal)
- **Normal day:** Suppose **1,000,000 users** click Logout over an 8-hour workday (`28,800 seconds`):
  $$\text{Logout RPS} = \frac{1{,}000{,}000}{28{,}800\text{ s}} \approx \mathbf{35\text{ RPS}}$$
  - Keys living in Redis at any moment (at most 30 min = `1,800 s` window):
    $$35\text{ /sec} \times 1{,}800\text{ s} \approx \mathbf{63{,}000\text{ keys}}$$
  - Memory per key (`revoked:jti:<36-char-guid>` + value `"1"` + Redis entry/TTL metadata ≈ `120–150 bytes`):
    $$63{,}000 \times 150\text{ B} \approx \mathbf{9.5\text{ MB}}$$
- **Extreme Thundering-Herd Scenario (e.g., 5:00 PM shift change — 2,000,000 users click Logout within the SAME 30-minute window):**
  - Logout RPS: `2,000,000 / 1,800 s ≈ 1,111 RPS`
  - Max keys simultaneously in Redis: `2,000,000 keys`
  - Redis RAM needed: `2,000,000 * 150 B ≈ 300 MB` (less than half a gigabyte of RAM — and **drops back to 0 MB** 30 minutes later!).

#### D. Load on Redis from Normal Protected API Requests (`[Authorize]`)
This is actually where the **highest** Redis traffic comes from — **not** `/logout`, but checking `EXISTS revoked:jti:{jti}` on every authenticated API request:
- Suppose `300,000` active users each send `1 API request every 15 seconds`:
  $$\text{API RPS} = \frac{300{,}000}{15\text{ s}} = \mathbf{20{,}000\text{ Redis } \texttt{EXISTS} \text{ ops/sec}}$$
- A single Redis node handles **80,000–100,000+ simple `EXISTS` commands/sec** at `< 1 ms` latency.
- Compare that to hitting SQL Server: **20,000 extra SQL `SELECT` queries/sec** would crush SQL Server CPU and connection pools, which is *exactly* why Redis sits in front for this check!

### 3.3 How Redis TTL Expiration Works Internally (Zero Per-Key Timers)

A common follow-up question is: *"If 100k–2M keys have a TTL, doesn't Redis spawn millions of background timers or scan the whole memory?"*

**No.** Redis does **not** create a timer or sleeping worker thread per key — it simply stores an **8-byte expiration timestamp** alongside the key in its expires dictionary and deletes expired keys using **two lightweight mechanisms**:

1. **Lazy Expiration (On Read):**
   - Whenever any command touches a key (e.g., `EXISTS revoked:jti:{jti}`), Redis first checks whether `now > key.expiresAt`.
   - If expired, Redis deletes it immediately and returns `0` (not found).
   - **Background CPU cost:** Zero for keys that are accessed again.
2. **Active Expiration (Bounded Random Sampling):**
   - A single internal tick (`serverCron`, ~10 times/sec by default) cleans keys that are never read again — **without scanning the whole database**:
     1. Samples **20 random keys** from the set of keys with a TTL.
     2. Deletes any of those 20 that have expired.
     3. **Adaptive rule:** If **> 25%** of the sampled keys were expired, it repeats another sample of 20 — stopping as soon as `< 25%` are expired **or** a tiny CPU time budget (~1 ms) is reached.
- **Result at 10M scale:** Setting TTL on 1M keys creates **0 OS timers/threads** and uses a strictly capped `O(1)` CPU slice per tick, so mass expirations never stall live `EXISTS revoked:jti:{jti}` API checks.

---

## 4. Production Considerations & Scaling Beyond 10M

If we actually deployed this to 10M+ users, here are the 4 production practices that keep it rock-solid:

1. **Batch-Purge Expired `RefreshTokens` in SQL Server**
   - Rotating refresh tokens creates historical rows (`RevokedAt != null`). Even with the filtered index (`WHERE [RevokedAt] IS NULL`) keeping active lookups fast, the table itself grows over months.
   - Run a scheduled background job (`BackgroundService` or SQL Agent job) deleting expired rows in small batches (to avoid table locks):
     ```sql
     DELETE TOP (10000)
     FROM RefreshTokens
     WHERE ExpiresAt < DATEADD(DAY, -7, SYSUTCDATETIME());
     ```
2. **Mass Revocation Without Tracking Every `jti` (`user:{userId}:valid_after`)**
   - If an Admin deactivates a user, resets their password, or the user clicks *"Logout from all devices"*, we don't know all `jti` values across their laptop + phone.
   - Instead, store **1 key per user** in Redis: `user:{userId}:valid_after = <unix_timestamp>` (TTL = `JWT_ACCESS_MINUTES`), and reject any JWT whose `iat < valid_after`.
3. **Redis High Availability & Scaling**
   - Use **Redis Cluster / Sentinel** if traffic exceeds ~80k `EXISTS`/sec or single-node failover is required (`revoked:jti:{jti}` keys shard evenly by `jti` hash with zero cross-key operations).
   - **Trade-off if Redis is temporarily unreachable:**
     - *Fail-closed* (reject requests with `503`/`401`): Maximum security (no logged-out token can ever slip through).
     - *Fail-open* (allow valid unexpired JWTs with warning logs): Maximum availability if a brief Redis blip shouldn't take down the entire Help Desk.
4. **Keep Access Token TTL Short (15–30 min)**
   - Shorter Access Token TTL = smaller Redis memory footprint (`TTL = exp - UtcNow`) and narrower window if Redis ever loses volatile state.
