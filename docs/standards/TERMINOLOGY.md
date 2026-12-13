# Terminology

One term for one concept; distinct concepts are never used as synonyms. Official protocol and product names keep their
spelling (Wake-on-LAN, Wi-Fi, NetBIOS, WinRM, PowerShell, Npcap, WinGet, iperf3).

## Preferred terms

| Use | Not | Note |
|---|---|---|
| IP address, MAC address | Ip address, Mac address, IP-address | |
| Hostname | host name, host-name | the name a host is known by (DNS, NetBIOS or mDNS); the grid column reads "Hostname". **Contract:** its export column name stays "Host Name" (IPM-DATA-011). |
| DNS name | | the name a DNS server returns; may differ from the host name (NetBIOS, mDNS) |
| Network adapter | NIC, card | the configured interface in the OS |
| Network interface | | SNMP/LLDP interfaces of a remote device |
| Subnet mask, prefix length, default gateway, DNS server | | |
| Response time | Response speed, ping speed | the measured round-trip time of a probe |
| Round-trip time (RTT) | latency (when meaning RTT) | |
| Packet loss, jitter | | |
| Throughput | bandwidth (when measured) | measured data rate |
| Bandwidth / link speed | throughput (when nominal) | nominal capacity of a link or adapter |
| Timeout | | no answer within the time limit |
| Port, target, host, device | | target = what the user enters; host = an address that answered; device = an identified host |
| Scan / discovery | | scan: active probes of the user's targets; discovery: listening or announcements |
| Settings (Options window) / properties / details | | |
| Last seen, first seen | | |
| Operating system, firmware version | OS (in labels) | |

## Distinctions that must stay exact

| Pair | Rule |
|---|---|
| Timeout vs connection refused | a refused TCP connection is an answer (host up, port closed); a timeout is no answer |
| Offline vs no response | "No response" when probes went unanswered; "offline" only with other evidence (history, ARP) |
| Unknown vs unsupported | unknown = not determined; unsupported = the platform or build cannot do it (with the reason) |
| Open, closed, filtered | open = connect succeeded; closed = refused; filtered/no response = no answer, not a classification |
| Reachable vs healthy | a TCP connect proves reachability, not that the service works |
| DNS failure vs unreachable | a failed lookup says nothing about the host's reachability |
| Interface speed vs measured throughput | the adapter's link speed is not a measurement |
| Physical vs logical interface | VLAN, tunnel and virtual adapters are logical |

## Units

Rates: bit/s, kbit/s, Mbit/s, Gbit/s (SI, 1000-based, lowercase k). Sizes: B, kB, MB, GB (SI) or KiB, MiB, GiB
(IEC, 1024-based) — never mixed in one value. Times: ms, s. Percent: "0.5 %" in UI text. See
[DATA-FORMATS.md](DATA-FORMATS.md).
All tools display these units (iPerf, interface monitor, Download Calculator). Older spellings ("Mbps", "kbps", "Kib/s")
are still accepted as input.
