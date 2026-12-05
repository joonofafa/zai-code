# KT Cloud diagnostics — read-only paths (symptom → checks)

Console menu paths and Open API (CloudStack-compatible) read calls. Menus/labels vary by platform (G/D) and zone. Open API work is async — reads are synchronous, but a create/change returns a job id to poll with `queryAsyncJobResult`.

## Server unreachable
- Console: `Servers > Networking` — firewall policies (is there an allow rule? default is Deny), public IP mapping, port forwarding / connection settings, Tier.
- Server state: `Servers` list, or Open API `listVirtualMachines` (state, nic, IP).
- Watch: VM metrics (CPU, Free Mem, Disk R/W, Net In/Out) — collected automatically a few minutes after creation.

## Network path
- Open API: `listNetworks` (Tiers), `listPublicIpAddresses`, `listPortForwardingRules`, `listFirewallRules`.
- Inter-Tier: confirm a firewall policy exists between the source and destination Tiers.
- D platform: security groups and network ACLs (stateless — check the return range).

## Load Balancer
- Watch: LB metrics (Requests, Throughput, Connections).
- Open API: `listLoadBalancerRules`, load-balancer / health-check configuration.
- Check firewall allows LB → backend, and the health-check port/path.

## Object Storage (S3-compatible)
- `s3api get-bucket-policy`, `get-object-acl`, `list-objects` against the KT Object Storage endpoint (gen 3.0).
- Confirm Access/Secret Key and its permissions; default ACL is private.

## DBaaS
- Watch: DB metrics (connections vs limit, memory, storage, MySQL/Keepalived process signals).
- Connectivity: firewall to the DB port + Tier path.

## K2P (Kubernetes)
- Console: K2P cluster/node state, cluster version.
- Pod/workload issues: use the `openshift-diagnostics` skill with `kubectl` against the cluster.

## Audit & change history
- Console: `IAM > Audit-Action` (operations), `IAM > Audit-User` (account/permission changes), per-service Resource Logs (virtual resources, network NAT/firewall, API, storage).

## Open API automation
- Poll `queryAsyncJobResult` for every create/change job — acceptance != completion.
- `401`/signature errors → Access/Secret Key or clock skew. Rate errors → back off.

## Monitoring (Watch) metric groups
- VM: 6 (CPU, Free Mem, Disk Read, Disk Write, Net In, Net Out)
- VR: 7 (the VM set + Conntrack)
- LB: 3 (Requests, Throughput, Connections)
- DB: 11; Autoscaling: 6
