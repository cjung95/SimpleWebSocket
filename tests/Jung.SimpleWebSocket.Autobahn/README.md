# Autobahn TestSuite

Runs the [Autobahn TestSuite](https://github.com/crossbario/autobahn-testsuite) (Docker image `crossbario/autobahn-testsuite`) against this library.

```bash
./run.sh        # needs Docker and the .NET SDK; takes about 15 minutes
```

- **Our server** (`Program.cs server`, an echo server on port 9002) is tested by the TestSuite in `fuzzingclient` mode. The TestSuite reaches it through `host.docker.internal`.
- **Our client** (`Program.cs client`) runs every case against the TestSuite in `fuzzingserver` mode (port 9001) and echoes every message.
- The reports go to `reports/server/index.html` and `reports/client/index.html` (not checked in).
- On Windows run the script in Git Bash (it sets `MSYS_NO_PATHCONV`). The message limits are raised to 32 MiB, because the cases send messages up to 16 MiB and the default `MaxTextBytes` is 10 MiB.
- Cases 12.* and 13.* (permessage-deflate) are excluded: the library does not negotiate extensions.

## Result (December 2026, .NET 10, Windows)

| Mode | OK | Non-strict | Informational | Failed |
|---|---|---|---|---|
| Server (fuzzingclient), 301 cases | 295 | 3 | 3 | 0 |
| Client (fuzzingserver), 301 cases | 292 | 6 | 3 | 0 |

The first run found a real bug: messages without payload (cases 1.1.1, 1.2.1, 6.1.1, 6.1.2, 9.7.1, 9.8.1) were dropped without an event. It is fixed (`EmptyMessageTests`).

### Accepted deviations

All of them come from the framing that `System.Net.WebSockets` does, not from code of this library. In each case the connection is closed correctly with the expected kind of close code; the TestSuite only wants it earlier or with another code.

- **4.1.3, 4.1.4, 4.2.3** (client only): reserved opcodes in the middle of a message. The connection is closed with 1002, but not as quickly as the TestSuite prefers.
- **5.15** (reserved bits, fragmentation order): closed with 1002, accepted as non-strict.
- **6.4.3, 6.4.4**: invalid UTF-8 in a fragmented text message is detected at the end of the message, not at the first bad byte (closed with 1007).
- **7.1.6, 7.13.1, 7.13.2**: informational. They show how a close with a large payload or an unusual close code ends (1000 and 1002).
