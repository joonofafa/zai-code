---
name: ktcloud-diagnostics
description: Use when a KT Cloud (kt cloud) workload is failing, unreachable, or slow — server not reachable, firewall/Tier blocking, public IP/port-forwarding issues, Load Balancer unhealthy, Object Storage access denied, DBaaS connectivity, K2P (Kubernetes), or Open API automation errors. Read-only investigation via console, Watch, and Open API first; changes only after the user confirms.
license: MATE Builder original — no third-party content
---

# KT Cloud diagnostics

## Ground rules
- **Confirm the target first:** the account, **zone**, and **platform** (G = CloudStack / Tier+firewall, D = OpenStack / security groups, or the newer unified platform). Controls and menus differ. State them in your answer. Never assume production.
- **Read-only by default.** Console views, Open API `list*`/`query*` calls, Watch metrics, and IAM Audit screens are safe.
- **Ask before any change, and say what it affects:** adding/editing firewall rules, port forwarding, public IP mapping, start/stop/reboot/delete of servers, LB changes, scaling, and any Open API deploy/update/delete call.
- **Never print secrets** (Open API Secret Key, Key4C material, DB passwords). **Open API work is asynchronous** — a successful call returns a job id; confirm with `queryAsyncJobResult` before concluding it worked.
- **Logs can contain personal or card data.** Fetch narrow windows and summarize.

## Triage flow
1. **Identity, zone, platform** (above), then the resource's own state in the console or `list*` Open API.
2. **Recent change:** `IAM > Audit-Action` and Resource Logs for the window — a firewall edit, a deploy, or a key change is a common trigger.
3. **Metrics:** `Monitoring > Watch` for the resource (collected automatically a few minutes after creation; custom metrics need the agent/Open API).
4. **Match the symptom** in `references/ktcloud-console-paths.md`.
5. **Report:** evidence, root cause, the proposed change (console step or Open API call) with its blast radius, and the rollback.

## Symptom traps (KT Cloud specific)
- **Server unreachable — check the firewall first.** A new server starts with a **default-Deny firewall**: all external traffic is blocked, only same-Tier private traffic works. The #1 cause of "can't connect" is a missing allow rule. Then confirm a **public IP is mapped and a port-forwarding / connection setting exists** (public IP is not auto-mapped, and the public↔private port rule must be explicit). Check the server state in the console.
- **Tier isolation.** Traffic between different Tiers also needs an explicit firewall policy — not just the public path. An app in Tier A failing to reach a DB in Tier B is usually this.
- **SSH / login.** Direct `root` SSH login is blocked — log in as the normal account and switch. On the D platform, access is key (PEM) based; a missing/wrong key looks like a hang or `Permission denied`.
- **Load Balancer unhealthy.** Check Watch LB metrics (Requests / Throughput / Connections) and the health-check target. Unhealthy usually means the firewall is not allowing the LB → server path, the health-check port/path is wrong, or the Tier route is missing.
- **Object Storage access denied / 403.** Check the Bucket Policy and Object ACL (default private), the Access/Secret Key and its permissions, and that the client points at the correct S3-compatible endpoint and generation (3.0).
- **DBaaS connectivity / performance.** Connectivity: firewall to the DB port and the Tier path. Performance: Watch DB metrics (connections near the limit, memory, storage, MySQL/Keepalived process signals). For query-level issues on a MySQL/MariaDB engine, work from the engine side; for PostgreSQL see the `postgresql-diagnostics` skill.
- **K2P (managed Kubernetes).** It is Cluster API based (possibly BYOH nodes). For pod/workload failures use the `openshift-diagnostics` skill with `kubectl`; for node or cluster-version issues, check the K2P console and the cluster/node state.
- **Open API automation failing.** Remember async: poll `queryAsyncJobResult` — the initial call "succeeding" only means the job was accepted. Signature/`401` errors point at the Access/Secret Key or clock skew. Back off on rate errors.
- **VR (Virtual Router).** A saturated connection table shows up as the Watch **Conntrack** metric climbing — new connections fail while existing ones work.

## Do not
- Do not edit firewall rules, remap IPs, start/stop/reboot, scale, or run Open API deploy/update/delete calls to "test" during diagnosis. Gather read-only evidence, propose the change with its blast radius and rollback, and let the user run it.
