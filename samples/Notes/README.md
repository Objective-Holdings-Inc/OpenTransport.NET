# Notes sample

A notes service and client on the OpenTransport session layer: one unary, one record hub and a client channel, over
WebTransport. `catalog.json` is the contract; the stubs and the client are generated from it.

## Run

```text
dotnet run --project samples/Notes
```

runs the whole flow in one process (unary, record, push, one refresh) and exits.

```text
dotnet run --project samples/Notes -- --serve
```

listens on loopback until stdin closes. It prints `url=`, `sha256=` (the certificate hash) and `ready`, then `push=` and
`closed <reason>` for the one session it accepts. The sample client connects with the origin `https://app.example`, and
that is the only `Origin` the host lets in.

## Letting a browser page in

A browser always sends an `Origin` with a WebTransport CONNECT, and the server refuses any origin that is not on its
allow list with 403 (OT-SES-012). To connect from a page that is served somewhere else, for example a test page on
`http://localhost` with a port the test runner chose, give the host that page's origin:

```text
dotnet run --project samples/Notes -- --serve --allow-origin http://localhost:51234
```

`--allow-origin` can be given any number of times; each value is added to the allow list next to `https://app.example`.

- The value is the exact text the browser sends: a lowercase `http` or `https` scheme, a lowercase host (a name, an IPv4
  address, or an IPv6 address in brackets, written the short way a browser writes it) and the port, which is left out
  only when it is the default of the scheme. `http://localhost:51234`, `https://127.0.0.1:44300` and
  `http://[::1]:3000` are origins; `HTTP://LOCALHOST:51234`, `http://localhost:51234/`, `http://localhost:80`,
  `http://127.1:3000` and `http://[0:0:0:0:0:0:0:1]:3000` are not (a browser writes them differently, so they would
  never match), and the sample refuses to start with them without repeating the value. An IPv4-mapped IPv6 address
  and a host that .NET writes another way (such as `loopback`) cannot be given; use the address or `localhost`.
- The library compares an origin with its allow list exactly, so there is no pattern: `http://localhost:51234` does not
  let in `http://localhost:51235`, `https://localhost:51234` or `http://localhost.evil.example:51234`. A page whose port
  is not known in advance needs the host to be started once that origin is known: the test runner starts the host with
  `--allow-origin`, for example from a driver process that the page reports its origin to.
- Without the flag nothing changes: only `https://app.example` is allowed (a request without an `Origin` is not a
  browser's and is not refused for it).
- The sample is not a deployment. A production server lists the origins its deployment allows, and no others.
