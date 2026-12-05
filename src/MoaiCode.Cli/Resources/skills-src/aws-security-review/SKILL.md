---
name: aws-security-review
description: Use when writing or reviewing AWS infrastructure for security and compliance — Terraform/CloudFormation/CDK/Pulumi, or live resource config (IAM, S3, KMS, EC2/VPC security groups, RDS, CloudTrail). Checks least privilege, encryption, public exposure, audit logging, and secrets. Read-only; proposes fixes, never applies them.
license: MATE Builder original — no third-party content
---

# AWS security & compliance review

Review the **rendered** infrastructure, not just the template. For Terraform, read `terraform plan` output (never `apply`); for CDK, review the synthesized template (`cdk synth`), not only the TypeScript. For live config, use read-only `describe`/`get`/`list` calls.

If an offline scanner is available, use it as a first pass and then verify by hand: `tfsec`, `checkov`, `cfn-nag`, `prowler`, `ScoutSuite`. In an air-gapped account these may be absent — fall back to the checklist below.

Report findings as **must fix / should fix / note**, each with `file:line` (or the resource ARN and field), the concrete risk, and the corrected snippet.

## Ground rules
- **Confirm the account and region first:** `aws sts get-caller-identity`, `aws configure list`. State the account id, alias, and region in your answer. Never assume prod or non-prod.
- **Read-only.** `get-*`, `list-*`, `describe-*`, `aws iam simulate-principal-policy`, `aws accessanalyzer` are safe. Do not `create`, `put`, `update`, `delete`, `attach`, or `apply`.
- **Never print secret material.** `aws secretsmanager get-secret-value`, `ssm get-parameter --with-decryption`, and `kms decrypt` expose plaintext. Reference secrets by ARN/name only; list keys, not values.
- **Logs and exports can hold personal or card data.** Summarize; never paste raw records.

## Checklist
### IAM & access
- No `"Action": "*"` with `"Resource": "*"` in a policy. No `AdministratorAccess` on service roles or human roles beyond break-glass.
- No long-lived IAM user access keys for workloads — use roles (instance profile, IRSA, task role). Flag keys older than the rotation standard and any key in an active IaC file.
- Root account: no access keys, MFA on, not used for daily work.
- Cross-account/assume-role trust policies pin the `Principal` and add a `Condition` (`sts:ExternalId`, `aws:SourceArn`, or `aws:PrincipalOrgID`) to avoid the confused-deputy problem.
- `PermissionsBoundary` and SCPs are applied where the standard requires. Prefer managed-by-reference over inline sprawl.

### Data protection (encryption)
- Encryption at rest is explicit: EBS (account default encryption on), S3 (SSE-KMS, not SSE-S3, for regulated data), RDS/Aurora (`storage_encrypted = true`), DynamoDB, EFS, SQS, SNS, backups/snapshots.
- KMS key policies do not grant `kms:*` to `"AWS": "*"`. Key rotation is enabled. Customer-managed keys (CMK) for regulated data, not AWS-managed, when the standard requires key control.
- TLS in transit: ALB/NLB listeners are HTTPS/TLS with a modern policy; no plaintext for data paths. S3 bucket policy denies `aws:SecureTransport = false`.

### Network exposure
- Security groups: no `0.0.0.0/0` (or `::/0`) ingress to 22 (SSH), 3389 (RDP), or database ports (3306/5432/1433/6379/27017). Admin access goes through SSM Session Manager or a bastion, not open SG.
- No sensitive workload (DB, internal app) in a public subnet with a public IP / auto-assign public IP on.
- VPC Flow Logs enabled. Security group rules are specific (port ranges and CIDRs scoped, descriptions present).

### Logging & audit
- CloudTrail: a multi-region trail, management + relevant data events, **log file validation on**, delivered to an S3 bucket with access logging and a restrictive policy (and ideally a separate log account). This is the integrity backbone for a financial audit.
- AWS Config recording the resource types in scope; GuardDuty enabled; Security Hub / Access Analyzer where the standard says.
- CloudWatch log groups have a retention (not "Never expire" by accident) and KMS encryption where required.

### Secrets & storage
- No hardcoded credentials, keys, tokens, or connection strings in IaC, user-data, env vars, Lambda env, or committed state. Grep for `AKIA`, `aws_secret`, `password`, `token`, `BEGIN .* PRIVATE KEY`. Use Secrets Manager / SSM Parameter Store.
- Terraform state is remote, encrypted, locked (S3 + DynamoDB or an encrypted backend), and never committed — state holds secrets in plaintext.
- S3: Block Public Access on at the account **and** bucket level; no public bucket policy or ACL unless it is an intentional, reviewed static-content bucket; default encryption and versioning on for regulated data.

### Compliance (financial / 금융)
- Data residency: resources in the approved region(s) only; no cross-region replication that moves regulated data out of scope.
- Retention and immutability for audit logs (S3 Object Lock / lifecycle) meet the retention standard.
- Separation of duties: the deployer role cannot also alter CloudTrail, KMS key policies, or audit buckets.

## Do not
- Do not create, modify, or delete any AWS resource as part of a review. Produce the findings, the corrected IaC, and the read-only evidence, and let the user apply it.
- See `references/aws-audit-commands.md` for the read-only CLI used to gather evidence.
