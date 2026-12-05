---
name: aws-diagnostics
description: Use when an AWS workload is failing, unreachable, or slow — EC2 not reachable, ALB/NLB 5xx or unhealthy targets, ECS tasks stopping, RDS/Aurora connectivity or performance, Lambda errors/throttling/timeouts, or IAM AccessDenied. Read-only investigation with the AWS CLI and CloudWatch first; changes only after the user confirms.
license: MATE Builder original — no third-party content
---

# AWS diagnostics

## Ground rules
- **Confirm the target first:** `aws sts get-caller-identity` and `aws configure list` (account, alias, region, profile). State them in your answer. Never assume production.
- **Read-only by default.** `describe-*`, `get-*`, `list-*`, CloudWatch `get-metric-*`/`filter-log-events`, `aws logs tail` are safe.
- **Ask before any change, and say what it affects:** `terminate/stop/reboot-instances`, `modify-*`, `delete-*`, `update-service`, `set-desired-capacity`, `put-*`, `run-task`, `invoke` (with side effects), `reboot-db-instance`, `failover-db-cluster`, deploys, and scaling.
- **Never print secrets.** Do not run `get-secret-value` / `get-parameter --with-decryption` to "check" a value.
- **Logs can contain personal or card data.** Fetch narrow windows (`--start-time`, `--since 10m`, `--filter-pattern`) and summarize.

## Triage flow
1. **Identity & region** (above), then the service's own status: `describe-*` the resource and read its state/reason fields.
2. **Recent change:** CloudTrail for the window — `aws cloudtrail lookup-events --start-time <t>` filtered by resource. Many "sudden" failures are a deploy or a config/SG edit.
3. **Metrics & logs:** CloudWatch metrics for the resource (CPU, connections, errors, target health) and the relevant log group (`aws logs tail <group> --since 15m --filter-pattern ERROR`).
4. **Match the symptom** in `references/aws-cli-commands.md` (symptom → likely cause → read-only checks).
5. **Report:** evidence lines, root cause, a proposed fix (CLI/IaC), its blast radius, and the rollback.

## Symptom traps
- **EC2 unreachable.** Check in order: instance `State` and the two **status checks** (`describe-instance-status` — system vs instance), the **security group** ingress, the **NACL** (stateless — needs the ephemeral return range too), the **route table** (IGW for public, NAT for private egress), a **public IP / EIP** actually attached, and the subnet's auto-assign. For OS/boot issues read the console output: `aws ec2 get-console-output`. Prefer SSM Session Manager over opening SSH.
- **ALB/NLB 5xx or `unhealthy`.** `describe-target-health` first. Unhealthy = the health-check path/port/protocol, the target SG allowing the LB SG, or the app not ready. 502 = target returned invalid/closed response or timed out; 503 = no healthy targets; 504 = target slower than the idle/response timeout. Confirm listener rules route to the right target group.
- **ECS.** A task that won't stay up: `describe-tasks` and read `stoppedReason` and each container's `exitCode`. Common: image pull (ECR auth / NAT missing in private subnet), task role vs execution role mix-up (execution role pulls the image and writes logs; task role is for the app), CPU/memory too low (OOM = exit 137), the `awslogs` driver pointing at a missing log group, or a failing container health check. For Kubernetes on EKS, use the `openshift-diagnostics` skill with `kubectl`.
- **RDS / Aurora.** Connectivity: SG, subnet route, and `PubliclyAccessible`. Performance: CloudWatch `CPUUtilization`, `DatabaseConnections` (near `max_connections`?), `FreeableMemory`, `FreeStorageSpace` (a full volume stops writes), `ReadLatency`/`WriteLatency`, and Performance Insights. For query-level issues, see the `postgresql-diagnostics` skill.
- **Lambda.** `Throttles` (reserved/account concurrency), `Errors` + `Duration` near the timeout, `Init Duration` (cold start). Check the function's log group for the stack trace, the execution role for `AccessDenied`, and VPC-attached functions for ENI/NAT egress problems.
- **AccessDenied (IAM).** Read the full message — it names the principal, action, and resource. Confirm with `aws iam simulate-principal-policy`. Causes: missing allow, an explicit deny or SCP, a resource policy (S3/KMS/SNS) not granting the principal, or a KMS key the role can't use. Do not "fix" by broadening to `*`.
- **Throttling / 5xx from an API** (`ThrottlingException`, `RequestLimitExceeded`): back off; check Service Quotas (`aws service-quotas get-service-quota`) before assuming an outage. Cross-check the AWS Health Dashboard.

## Do not
- Do not stop, terminate, modify, scale, redeploy, or fail over anything to "test" during diagnosis. Gather read-only evidence, propose the change with its blast radius and rollback, and let the user run it.
