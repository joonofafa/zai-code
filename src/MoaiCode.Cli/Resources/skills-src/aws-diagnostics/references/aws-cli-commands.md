# AWS diagnostics — read-only commands (symptom → checks)

Confirm first: `aws sts get-caller-identity`, `aws configure list`. Pass `--region`/`--profile` explicitly.

## EC2 unreachable
- `aws ec2 describe-instances --instance-ids <id> --query 'Reservations[].Instances[].{state:State.Name,ip:PublicIpAddress,priv:PrivateIpAddress,sg:SecurityGroups,subnet:SubnetId}'`
- `aws ec2 describe-instance-status --instance-ids <id>` (system vs instance checks)
- `aws ec2 get-console-output --instance-id <id> --output text`
- SG: `aws ec2 describe-security-groups --group-ids <sg>`
- Routing: `aws ec2 describe-route-tables --filters Name=association.subnet-id,Values=<subnet>`
- NACL: `aws ec2 describe-network-acls --filters Name=association.subnet-id,Values=<subnet>`

## ELB / ALB / NLB
- `aws elbv2 describe-target-health --target-group-arn <arn>`
- `aws elbv2 describe-target-groups --target-group-arns <arn>` (health-check path/port/protocol)
- `aws elbv2 describe-listeners --load-balancer-arn <arn>`; `describe-rules --listener-arn <arn>`
- 5xx metrics: CloudWatch `HTTPCode_ELB_5XX_Count`, `HTTPCode_Target_5XX_Count`, `TargetResponseTime`

## ECS
- `aws ecs describe-services --cluster <c> --services <s>` (events, desired vs running)
- `aws ecs list-tasks --cluster <c> --service-name <s> --desired-status STOPPED`
- `aws ecs describe-tasks --cluster <c> --tasks <id> --query 'tasks[].{stopped:stoppedReason,containers:containers[].{name:name,exit:exitCode,reason:reason}}'`

## RDS / Aurora
- `aws rds describe-db-instances --db-instance-identifier <id> --query 'DBInstances[].{status:DBInstanceStatus,pub:PubliclyAccessible,sg:VpcSecurityGroups,az:AvailabilityZone}'`
- `aws rds describe-events --source-identifier <id> --source-type db-instance --duration 1440`
- Metrics: `CPUUtilization`, `DatabaseConnections`, `FreeableMemory`, `FreeStorageSpace`, `ReadLatency`, `WriteLatency`

## Lambda
- `aws lambda get-function-configuration --function-name <fn>` (timeout, memory, role, VPC)
- Metrics: `Errors`, `Throttles`, `Duration`, `ConcurrentExecutions`
- `aws logs tail /aws/lambda/<fn> --since 15m --filter-pattern '?ERROR ?Task timed out'`

## IAM access denied
- `aws iam simulate-principal-policy --policy-source-arn <arn> --action-names <svc:Action> --resource-arns <res>`
- `aws cloudtrail lookup-events --lookup-attributes AttributeKey=EventName,AttributeValue=<Action> --start-time <t>`

## Metrics & logs (generic)
- `aws cloudwatch get-metric-statistics --namespace <ns> --metric-name <m> --dimensions Name=<k>,Value=<v> --start-time <t> --end-time <t> --period 300 --statistics Average Maximum`
- `aws cloudwatch describe-alarms --state-value ALARM`
- `aws logs tail <group> --since 15m --filter-pattern ERROR`

## Quotas & health
- `aws service-quotas get-service-quota --service-code <svc> --quota-code <code>`
- `aws health describe-events` (Business/Enterprise support)
