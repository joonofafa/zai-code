---
name: ktcloud-security-review
description: Use when reviewing KT Cloud (kt cloud) infrastructure for security and compliance — console configuration or Open API automation covering IAM, Tier/firewall, public IP, Object Storage, Key4C (KMS), and audit logs. KT Cloud has no official Terraform provider; review the console config and Open API scripts. Read-only; proposes fixes, never applies them.
license: MATE Builder original — no third-party content
---

# KT Cloud security & compliance review

KT Cloud is managed through the console and the **Open API** (CloudStack-compatible on the G platform, OpenStack-based on the D platform; a newer unified KT Cloud platform also exists). There is **no official Terraform provider** — automation is Open API (often a Python SDK) or a community Terraform fork. Review the live console configuration and any Open API/IaC scripts.

**Confirm the platform and zone first** — controls differ. The G platform uses **Tier + firewall**; the D platform adds OpenStack-style **security groups / network ACLs**. State the account, zone, and platform in your answer. When a product name, CSAP grade, or option is version- or zone-specific, say "verify in the console/official manual" rather than asserting it.

Report findings as **must fix / should fix / note**, each with the resource (and `file:line` for scripts), the concrete risk, and the corrected setting.

## Ground rules
- **Read-only.** Console view, Open API `list*`/`query*` calls, and Watch/Audit screens are safe. Do not create, deploy, update, or delete.
- **Never print secret material.** The Open API Secret Key, Key4C key material, and DB passwords are secrets — reference them by name, never dump the value.
- **Audit exports and logs can hold personal or card data.** Summarize; never paste raw records.

## Checklist
### IAM & access
- IAM policies grant least privilege: scope to the specific service, resource, and action (for example start/stop on named servers), not an account-wide allow. Group with Policy Groups; avoid per-user sprawl.
- Root account is separated from daily work and protected with MFA (SMS/Email OTP). IAM users have MFA assigned and an allowed-IP restriction where the standard requires.
- Open API **Access Key / Secret Key** are rotated, scoped to a least-privilege user, and never committed to code or stored in a script/repo. One key per automation identity.
- Login lockout is on (default locks after repeated failures). Removed staff → user disabled/deleted promptly.

### Network exposure
- The **firewall default-Deny is preserved**. No allow rule opens SSH/RDP or a DB port (3306/5432/1433/6379) to `0.0.0.0/0`; admin access is from fixed source ranges only. Review the per-rule risk level the console shows.
- **Tier (subnet) segmentation** is intentional: sensitive workloads are in their own Tier, and inter-Tier paths are allowed explicitly, not blanket-opened.
- **Public IP + port forwarding / connection settings** expose only the ports that must be public. No wildcard forwarding. A public IP on a DB or internal app is a finding.
- On the D platform, also review security groups and network ACLs (stateless — check the return path).

### Object Storage
- Buckets are **private by default**. A Bucket Policy that allows anonymous access exists only on a reviewed, intentionally-public (static content) bucket. Object ACLs are private; no account-wide public read.
- Use the current Object Storage generation (3.0) for new workloads. Access is S3-API compatible — treat keys and bucket policies with the same rigor as S3.

### Encryption & keys (Key4C)
- Keys live in **Key4C (HSM-backed KMS)**, not hardcoded. For data requiring customer key control, use a customer-managed / BYOK key, not only a provider-managed key.
- The Key4C **access filter** (server IP / registered client) restricts who can use each key, and administrator vs user permissions are separated. Storage and in-transit encryption are enabled where the standard requires; LB listeners use TLS with a current policy.

### Audit & monitoring
- **IAM Audit** is relied on for account/action history (Audit-User = account changes, Audit-Action = operations), plus Resource Logs for virtual resources, network (NAT, firewall rule changes), API, and storage. Confirm these are enabled and retained to the audit standard — this is the integrity backbone for a financial audit.
- **kt cloud watch** alarms cover security-relevant signals, and alarm destinations reach the on-call/security team.

### Security services & compliance (금융 / 공공)
- Public web endpoints sit behind **WAF / WAF Pro**; DDoS-exposed services use **CleanZone (클린존)**; the account is under **security monitoring (IPS Managed)**. Public certificates are managed in Certificate Manager, not ad-hoc.
- The workload runs in a zone/platform with the **CSAP** certification its sector requires (public sector → CSAP-certified platform; financial → financial zone with the required 금융보안원 integration). Verify the current CSAP grade in the KISA certification list rather than assuming it. Data stays in the approved zone (residency), and audit-log retention meets the standard.

## Do not
- Do not change any KT Cloud setting as part of a review. Produce the findings, the corrected configuration/script, and the read-only evidence, and let the user apply it.
- See `references/ktcloud-checks.md` for the console paths and read-only Open API calls used to gather evidence.
