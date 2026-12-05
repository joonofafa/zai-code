# KT Cloud read-only review paths

Console menu paths and Open API (CloudStack-compatible, `list*`/`query*`) read calls. No changes. The Open API returns job ids for async work; reads are synchronous. Product names and menu labels vary by platform (G/D) and zone — confirm in the console.

## IAM & access
- Console: `IAM > User`, `IAM > Policy`, `IAM > Policy Group` — review policy scope (service/resource/action), group membership, per-user attachments.
- Console: `User > 내 계정 > 계정 설정` — Root login method (ID/PW + OTP), MFA.
- Console: `IAM > Audit-User` — account/permission change history; allowed-IP settings.
- Keys: confirm Access/Secret Key owners and last use; one least-privilege user per automation.

## Network
- Console: `Servers > Networking` — firewall policies (default Deny, per-rule risk level), Tier list, public IP mappings, port forwarding / connection settings.
- Open API (Network category): `listNetworks`, `listPublicIpAddresses`, `listPortForwardingRules`, `listFirewallRules`, `listLoadBalancerRules`.
- D platform: review security groups and network ACLs (stateless — check return path).

## Object Storage
- Console: storage bucket list — per-bucket Bucket Policy and default ACL; confirm private unless an intentionally public bucket.
- S3-API compatible: `s3api get-bucket-policy`, `get-bucket-acl`, `get-object-acl`, `get-public-access` equivalents against the KT Object Storage endpoint (3.0).

## Encryption & keys (Key4C)
- Key4C console: key inventory (provider-managed vs BYOK), access filter (server IP / registered client), admin vs user permission split, algorithm, rotation/retirement state, dashboard.

## Audit & monitoring
- Console: `IAM > Audit-User`, `IAM > Audit-Action`; per-service Resource Log (virtual resources, network NAT/firewall, API, storage) — confirm enabled and retained.
- Console: `Monitoring > Watch` — Metric and Alarm; confirm security-relevant alarms and reachable destinations.

## Security services
- Console: security monitoring (IPS Managed) status; `WAF / WAF Pro` instances for public web (Zone/Tier/spec); CleanZone (DDoS); Certificate Manager inventory and expiry.

## Compliance
- CSAP: check the current grade and scope in the KISA cloud-security-certification list for the platform/zone in use (do not assume). Financial zone: confirm the required 금융보안원 integration.
- Residency: all resources in the approved zone; audit-log retention meets the standard.
