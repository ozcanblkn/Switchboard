# HL7 v2 to FHIR R4

`samples/config/templates/fhir.js` is a code template library that turns HL7 v2 messages into FHIR R4 resources. Like every file in `templates/`, its functions are available in all scripts. Copy it into your own configuration and adapt it. The mapping is a starting point, not a certified profile: check it against the profile your FHIR server or national exchange expects.

```js
tmp = fhirPatient(msg);      // one Patient
tmp = fhirAdtBundle(msg);    // transaction Bundle: Patient + Encounter
tmp = fhirOruBundle(msg);    // transaction Bundle: Patient + Observations + DiagnosticReport
```

In a destination transformer, assigning `tmp` sends the resource instead of the HL7 message. Set `outboundDataType` to `json`. The sample channels use it this way:

- `fhir-patients` writes a Patient per MRN and an ADT Bundle per message, and can post the Bundles to a FHIR server.
- `lab-results` writes an ORU Bundle per result message.

## Bundles

Both Bundles are `transaction` Bundles, posted to the server base URL in one request. Each entry has a `urn:uuid:` full URL, and references between entries use those URLs, so the server links the Encounter or Observations to the Patient it creates or finds.

An entry whose resource has an identifier is a conditional update: `PUT Patient?identifier=<system>|<value>`. Sending the same message twice updates the same resources instead of creating duplicates. This matters because interfaces resend: after a timeout, on reprocessing, or when the sender replays a day.

Fields that are empty in the message are left out of the resource rather than sent as `""`, which most FHIR servers reject.

## Identifier systems

FHIR identifiers need a system URI. The templates build one from the assigning authority and identifier type in the message: `PID-3.4` and `PID-3.5` give `urn:switchboard:id:NORTH:MR`. Replace `fhirIdentifierSystem` with your organisation's OIDs or URLs before you connect to a shared server, for example from a lookup table:

```js
function fhirIdentifierSystem(authority, type) {
  return lookup('identifier-systems', authority + ':' + type, 'urn:switchboard:id:' + authority + ':' + type);
}
```

## Patient (PID)

| FHIR | HL7 v2 | Notes |
|---|---|---|
| `identifier[]` | every repetition of `PID-3` | value `.1`, system from `.4` and `.5`, type from `.5` (v2-0203, `MR` when empty) |
| `name[0].family` / `given` / `prefix` | `PID-5.1` / `.2`, `.3` / `.5` | `use` is `official` |
| `gender` | `PID-8` | `M` male, `F` female, `O`/`A` other, anything else unknown |
| `birthDate` | `PID-7` | date part only |
| `address[0]` | `PID-11` | line `.1`, `.2`; city `.3`; state `.4`; postal code `.5`; country `.6` |
| `telecom[]` | `PID-13.1`, `PID-14.1` | home and work phone |
| `deceasedBoolean` | `PID-30` | only when `Y` |

## Encounter (PV1)

| FHIR | HL7 v2 | Notes |
|---|---|---|
| `identifier[0]` | `PV1-19` | visit number |
| `status` | trigger event (`MSH-9.2`, else `EVN-1`) | A01, A02, A04, A06, A07, A08, A13 in-progress; A03 finished; A05 planned; A11 entered-in-error; A38 cancelled |
| `class` | `PV1-2` | v3 ActCode: `I` IMP, `O`/`R` AMB, `E` EMER, `P` PRENC, `B` OBSENC |
| `subject` | the Bundle's Patient | |
| `period.start` / `end` | `PV1-44` / `PV1-45` | |
| `location[0].location.display` | `PV1-3.1` / `.2` / `.3` | ward / room / bed |
| `hospitalization.dischargeDisposition` | `PV1-36` | |

## Observation (OBX)

| FHIR | HL7 v2 | Notes |
|---|---|---|
| `identifier[0]` | `OBR-3` (else `OBR-2`, else `MSH-10`) and the OBX position | stable across resends |
| `status` | `OBX-11` | `F` final, `C` corrected, `P` preliminary, `R`/`I` registered, `X` cancelled, `W` entered-in-error |
| `category` | | `laboratory` |
| `code` | `OBX-3` | system `http://loinc.org` when `OBX-3.3` is `LN` |
| `valueQuantity` | `OBX-5`, `OBX-6` | for `NM` and `SN`; the unit is used as the UCUM code |
| `valueCodeableConcept` | `OBX-5` | for `CE` and `CWE` |
| `valueString` | `OBX-5` | any other value type, unescaped |
| `referenceRange` | `OBX-7` | `12-16` becomes low and high, `<5` high, `>100` low, anything else text |
| `interpretation` | `OBX-8` | v3 ObservationInterpretation: N, L, H, LL, HH, A, AA, LU, HU |
| `effectiveDateTime` | `OBX-14`, else `OBR-7` | |

## DiagnosticReport (OBR)

| FHIR | HL7 v2 | Notes |
|---|---|---|
| `identifier[0]` | `OBR-3` (else `OBR-2`) | filler order number |
| `basedOn[0].identifier` | `OBR-2` | placer order number |
| `status` | `OBR-25` | same codes as OBX-11 |
| `category` | `OBR-24` | v2-0074, `LAB` when empty |
| `code` | `OBR-4` | |
| `effectiveDateTime` / `issued` | `OBR-7` / `OBR-22` | |
| `result[]` | the Bundle's Observations | |

## What is not mapped

- `NK1` (related persons), `AL1` (allergies), `DG1` (conditions), `IN1` (coverage), `ORC` (ServiceRequest) and `NTE` notes.
- Units are passed through as UCUM codes without checking them. Lab systems often send local spellings such as `x10^3/uL` where UCUM expects `10*3/uL`; translate them with a lookup table if your server validates units.
- Merges (A40) and patient identifier changes need a server-side operation; the templates do not build them.

The tests in `tests/Switchboard.Tests/FhirTemplateTests.cs` run the templates through a channel and show the expected output for each case.
