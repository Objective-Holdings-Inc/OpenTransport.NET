# Glossary

- **Slot**: one kind of value on the wire (an integer width, a float, a decimal, a string, an object).
  The slot table is `OpenTransport` `spec/slots.json`.
- **Strict reader**: a reader that accepts exactly one form per slot and refuses everything else with
  a named reason.
- **Vector**: a golden example (bytes and value) or a refusal (bytes and reason) from the shared spec.
- **Pending-owner**: a vector or rule marked as waiting for the owner's answer; the runner reports it
  and does not run it. The pinned spec marks none (design lock D19 answered the last one), and the tests assert that.
- **Member order**: the total order of an object's members, by inheritance level, then `Order`, then
  name as ordinal UTF-8 bytes.
- **Position**: the 0-based rank of a member in the member order; on MessagePack an object is an array and a member
  sits at its position, on JSON the keys follow the same order.
- **Tag**: the rank of a union case's id among the union's case ids by UTF-8 bytes; the first item of a MessagePack
  union array (`$type` holds the id itself on JSON).
- **BID**: binary integer decimal, the encoding .NET 11 uses for `Decimal32`, `Decimal64` and
  `Decimal128`; the wire uses it, big-endian.
