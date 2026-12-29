; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
OTS0001 | OpenTransport.Serialization | Error | contract-missing
OTS0002 | OpenTransport.Serialization | Error | contract-argument
OTS0003 | OpenTransport.Serialization | Error | member-unmarked
OTS0004 | OpenTransport.Serialization | Error | member-name
OTS0006 | OpenTransport.Serialization | Error | member-argument
OTS0008 | OpenTransport.Serialization | Error | known-type
OTS0010 | OpenTransport.Serialization | Error | enum-member-value
OTS0011 | OpenTransport.Serialization | Error | collection-contract
OTS0012 | OpenTransport.Serialization | Error | foreign-attribute
OTS0013 | OpenTransport.Serialization | Error | no-slot
OTS0014 | OpenTransport.Serialization | Error | duplicate-type-name
OTS0015 | OpenTransport.Serialization | Error | not-sealed
OTS0016 | OpenTransport.Serialization | Error | duplicate-order
OTS0017 | OpenTransport.Serialization | Error | negative-order
OTS0018 | OpenTransport.Serialization | Error | duplicate-member-name
OTS0019 | OpenTransport.Serialization | Error | invalid-member-name
OTS0020 | OpenTransport.Serialization | Error | invalid-case-id
OTS0022 | OpenTransport.Serialization | Error | not-immutable-member
OTS0023 | OpenTransport.Serialization | Error | mutable-collection
OTS0024 | OpenTransport.Serialization | Error | not-a-record
OTS0025 | OpenTransport.Serialization | Error | not-constructible
OTS0026 | OpenTransport.Serialization | Error | invalid-map-key
OTS0027 | OpenTransport.Serialization | Error | internal-error
OTS0028 | OpenTransport.Serialization | Error | generic-too-deep
OTS0029 | OpenTransport.Serialization | Error | catalog-info
OTS0030 | OpenTransport.Serialization | Error | catalog-name
OTS0031 | OpenTransport.Serialization | Error | catalog-enum
OTS0032 | OpenTransport.Serialization | Error | invalid-text
OTS0033 | OpenTransport.Serialization | Error | catalog-generic
OTS0034 | OpenTransport.Serialization | Error | catalog-union
OTS0035 | OpenTransport.Serialization | Error | uninhabitable-type
OTS0036 | OpenTransport.Serialization | Error | client-default
OTS0037 | OpenTransport.Serialization | Error | catalog-service
OTS0038 | OpenTransport.Serialization | Error | catalog-operation
OTS0039 | OpenTransport.Serialization | Error | catalog-security
OTS0040 | OpenTransport.Serialization | Error | catalog-record-hub
OTSV0002 | OpenTransport.Server | Error | invalid-server-attribute
OTSV0003 | OpenTransport.Server | Error | invalid-operation-signature
OTSV0004 | OpenTransport.Server | Error | invalid-import
OTSV0005 | OpenTransport.Server | Error | dead-import
OTSV0006 | OpenTransport.Server | Error | duplicate-import
OTSV0007 | OpenTransport.Server | Error | ambiguous-type-name
OTSV0008 | OpenTransport.Server | Error | unbound-push-hub
OTSV0009 | OpenTransport.Server | Warning | unimported-assembly
OTSV0010 | OpenTransport.Server | Warning | uninherited-hub-member
