# Network protocols

Feature-to-standard map for what IPMaster implements. "Native" = IPMaster's own code or the .NET runtime; "Library" = a
pinned NuGet dependency; "External" = a separately installed tool. Conformance status per row is in
[docs/QUALITY.md](../QUALITY.md): unit and loopback tests cover parsing and
error paths; interoperability with real equipment is verified only where stated there.

| Area | Standards | Implementation | Notes and deviations |
|---|---|---|---|
| IPv4 / IPv6 addressing | RFC 791, RFC 4291, RFC 4632 (CIDR), RFC 5952 (text form), RFC 6890 (special-purpose registry), RFC 1918, RFC 4193, RFC 3021 (/31) | Native (`TargetParser`, IP calculator) | special-purpose ranges labelled from the IANA registry |
| ICMP / ICMPv6 echo | RFC 792, RFC 4443, RFC 1122 | Native (.NET `Ping`) | raw ICMP needs privileges on Linux/macOS; then reported Unsupported |
| Path MTU | RFC 1191, RFC 8201 | Native (DF pings) | |
| ARP / Neighbour Discovery | RFC 826, RFC 5227 (probe), RFC 4861 | Native (SendARP, neighbour table, Npcap/libpcap probes) | ARP probes need packet capture |
| TCP / UDP | RFC 9293, RFC 768 | Native | a refused connection is an answer, a timeout is not |
| DNS | RFC 1035, RFC 3597, RFC 4343, RFC 6891 (EDNS), RFC 7766 (TCP), RFC 2317 | Native (`DnsClient`) | truncated UDP replies retry over TCP |
| DHCP | RFC 2131, RFC 2132 | Native (discovery, isolated lab server) | DHCPv6 not implemented |
| SNMP | RFC 1157 (v1), RFC 3416 (v2c), RFC 3414 (USM v3), RFC 3826 (AES) | Library (Lextm.SharpSnmpLib 12.5.7, deprecated upstream: DEP-1) | |
| LLDP / CDP | IEEE 802.1AB via LLDP-MIB; CISCO-CDP-MIB | Native over SNMP | read-only; links as devices report them |
| mDNS / DNS-SD | RFC 6762, RFC 6763 | Native | |
| SSDP (UPnP) | UPnP Device Architecture | Native | |
| WS-Discovery / ONVIF | OASIS WS-Discovery 1.1, ONVIF | Native | credentials sent only to the responder |
| HTTP | RFC 9110, RFC 9112 | Native (.NET `HttpClient`) | |
| TLS | RFC 8446, RFC 5246 | Native (.NET `SslStream`, OS crypto) | certificates validated unless the user adds one SHA-256 exception |
| SSH | RFC 4253, RFC 4252 | Library (SSH.NET) | host keys pinned (known hosts) |
| LDAP | RFC 4511, RFC 4515 (filters), RFC 4513 (StartTLS) | Library (System.DirectoryServices.Protocols) | STARTTLS and LDAPS |
| NTP | RFC 5905 | Native | client only |
| SMTP | RFC 5321, RFC 3207 (STARTTLS), RFC 6409 (submission), RFC 3463 (enhanced codes) | Library (MailKit) | client tester |
| SMTP server (mail capture) | RFC 5321, RFC 3207 (STARTTLS), RFC 8314 (implicit TLS), RFC 4954 (AUTH), RFC 1870 (SIZE) | Library (SmtpServer) | stores messages, never relays; MIME parsed by MimeKit |
| Syslog | RFC 5424, RFC 3164, RFC 6587 (TCP framing) | Native receiver | |
| Wake-on-LAN | AMD Magic Packet | Native | |
| Wi-Fi | IEEE 802.11 (scan data from the OS) | Native (Windows Native Wifi API) | Windows only |
| Ethernet / VLAN | IEEE 802.3, 802.1Q | via the OS and captured frames | no VLAN configuration |
| IDNA | RFC 5891 | Native (.NET `IdnMapping`) where host names are resolved | |
| Nmap, Python, iperf3/iperf2 | — | External | detected and verified by the External Tools Manager |

## Requirements

| ID | Requirement | Pri. | Acceptance | Verification |
|---|---|---|---|---|
| IPM-NET-001 | Parsers reject malformed input without exceptions escaping to the UI (bounded lengths, no unbounded allocation) | P1 | fuzz-style and malformed-input unit tests per parser | Auto |
| IPM-NET-002 | Every network operation has a timeout and honours cancellation | P1 | tests with silent fixtures | Auto |
| IPM-NET-003 | Results keep the distinctions in TERMINOLOGY.md (timeout ≠ refused, unknown ≠ unsupported) | P1 | typed `Observation<T>` states | Auto + Review |
| IPM-NET-004 | Development and tests use loopback fixtures and synthetic data; never real infrastructure | P1 | review; fixtures in tests | Review |
| IPM-NET-005 | Platform limits are reported as Unsupported with a reason, not as a generic failure | P1 | capability checks | Auto |
| IPM-NET-006 | A protocol listed here that is not implemented is not claimed in UI, docs or website | P1 | doc review | Review |
