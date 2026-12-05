# AWS read-only audit commands

All read-only. Confirm identity first: `aws sts get-caller-identity`, `aws configure list`. Add `--region <r>` / `--profile <p>` explicitly.

## IAM & access
- Credential hygiene: `aws iam generate-credential-report` then `aws iam get-credential-report --query Content --output text | base64 -d`
- Keys per user: `aws iam list-access-keys --user-name <u>`; last used: `aws iam get-access-key-last-used --access-key-id <id>`
- Admin / wildcard policies: `aws iam list-policies --scope Local`, then `aws iam get-policy-version`
- Effective permissions: `aws iam simulate-principal-policy --policy-source-arn <arn> --action-names <svc:Action>`
- Unused access / public & cross-account exposure: `aws accessanalyzer list-findings --analyzer-arn <arn>`
- Password policy / MFA: `aws iam get-account-password-policy`, `aws iam list-virtual-mfa-devices`

## S3
- Account Block Public Access: `aws s3control get-public-access-block --account-id <acct>`
- Per bucket: `aws s3api get-public-access-block --bucket <b>`, `get-bucket-policy-status --bucket <b>`, `get-bucket-encryption`, `get-bucket-versioning`, `get-bucket-logging`, `get-bucket-acl`

## Encryption / KMS
- EBS default: `aws ec2 get-ebs-encryption-by-default`
- Keys and rotation: `aws kms list-keys`, `aws kms get-key-rotation-status --key-id <id>`, `aws kms get-key-policy --key-id <id> --policy-name default`
- RDS: `aws rds describe-db-instances --query 'DBInstances[].{id:DBInstanceIdentifier,enc:StorageEncrypted,pub:PubliclyAccessible}'`

## Network
- Open SGs: `aws ec2 describe-security-groups --query "SecurityGroups[?IpPermissions[?contains(to_string(IpRanges),'0.0.0.0/0')]].GroupId"`
- Public instances: `aws ec2 describe-instances --query 'Reservations[].Instances[?PublicIpAddress!=null].[InstanceId,PublicIpAddress,SubnetId]'`
- Flow logs: `aws ec2 describe-flow-logs`

## Logging & audit
- Trails: `aws cloudtrail describe-trails`, `aws cloudtrail get-trail-status --name <t>`, `aws cloudtrail get-event-selectors --trail-name <t>`
- Validate log file integrity: `aws cloudtrail validate-logs --trail-arn <arn> --start-time <t>`
- Config: `aws configservice describe-configuration-recorders`, `describe-delivery-channels`
- GuardDuty / Security Hub: `aws guardduty list-detectors`, `aws securityhub get-enabled-standards`
- Log group retention: `aws logs describe-log-groups --query 'logGroups[?retentionInDays==null].logGroupName'`

## Secrets (list only — never fetch values)
- `aws secretsmanager list-secrets --query 'SecretList[].Name'`
- `aws ssm describe-parameters --query 'Parameters[?Type==`SecureString`].Name'`
