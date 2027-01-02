// HL7 v2 -> FHIR R4 mappings shared by every channel. See docs/fhir.md for the field-by-field mapping.
//
//   tmp = fhirPatient(msg);          one Patient from PID
//   tmp = fhirAdtBundle(msg);        transaction Bundle: Patient + Encounter from an ADT message
//   tmp = fhirOruBundle(msg);        transaction Bundle: Patient + DiagnosticReport + one Observation per OBX
//
// The Bundles use conditional references, so posting the same message twice updates the same resources
// instead of creating duplicates. Empty values are left out rather than sent as "".

var FHIR_SYSTEMS = {
  loinc: 'http://loinc.org',
  ucum: 'http://unitsofmeasure.org',
  v2_0203: 'http://terminology.hl7.org/CodeSystem/v2-0203',
  actCode: 'http://terminology.hl7.org/CodeSystem/v3-ActCode',
  interpretation: 'http://terminology.hl7.org/CodeSystem/v3-ObservationInterpretation',
  observationCategory: 'http://terminology.hl7.org/CodeSystem/observation-category',
  diagnosticService: 'http://terminology.hl7.org/CodeSystem/v2-0074'
};

// Namespace for identifiers, built from the assigning authority: urn:switchboard:id:<authority>:<type>.
// Replace it with your organisation's OID or URL when you know it, e.g. in a lookup table.
function fhirIdentifierSystem(authority, type) {
  return 'urn:switchboard:id:' + (authority || 'local') + ':' + (type || 'MR');
}

// Drops undefined, null, "" and empty arrays or objects, so resources stay valid and small.
function fhirClean(value) {
  if (Array.isArray(value)) {
    var items = value.map(fhirClean).filter(function (v) { return v !== undefined; });
    return items.length ? items : undefined;
  }
  if (value !== null && typeof value === 'object') {
    var out = {}, any = false;
    for (var k in value) {
      var v = fhirClean(value[k]);
      if (v !== undefined) { out[k] = v; any = true; }
    }
    return any ? out : undefined;
  }
  return value === '' || value === null ? undefined : value;
}

function fhirGender(code) {
  return { M: 'male', F: 'female', O: 'other', A: 'other', U: 'unknown' }[code] || 'unknown';
}

// HL7 DTM to a FHIR dateTime or date; "" when the value is not a date.
function fhirDate(dtm) {
  return dtm ? hl7.toIso(dtm) : '';
}

function fhirPatientIdentifier(msg) {
  return {
    system: fhirIdentifierSystem(msg.get('PID-3.4'), msg.get('PID-3.5')),
    value: msg.get('PID-3.1')
  };
}

// Conditional reference to the patient, resolved by the server: Patient?identifier=system|value.
function fhirPatientSearch(msg) {
  var id = fhirPatientIdentifier(msg);
  return 'Patient?identifier=' + encodeURIComponent(id.system + '|' + id.value);
}

function fhirPatient(msg) {
  var identifiers = [];
  // every repetition of PID-3: MRN, national id, insurance number...
  for (var r = 1; msg.exists('PID-3[' + r + '].1'); r++) {
    identifiers.push({
      system: fhirIdentifierSystem(msg.get('PID-3[' + r + '].4'), msg.get('PID-3[' + r + '].5')),
      value: msg.get('PID-3[' + r + '].1'),
      type: { coding: [{ system: FHIR_SYSTEMS.v2_0203, code: msg.get('PID-3[' + r + '].5') || 'MR' }] }
    });
  }
  return fhirClean({
    resourceType: 'Patient',
    identifier: identifiers,
    name: [{
      use: 'official',
      family: msg.get('PID-5.1'),
      given: [msg.get('PID-5.2'), msg.get('PID-5.3')],
      prefix: [msg.get('PID-5.5')]
    }],
    gender: fhirGender(msg.get('PID-8')),
    birthDate: fhirDate(msg.get('PID-7')).substring(0, 10),
    address: [{
      line: [msg.get('PID-11.1'), msg.get('PID-11.2')],
      city: msg.get('PID-11.3'),
      state: msg.get('PID-11.4'),
      postalCode: msg.get('PID-11.5'),
      country: msg.get('PID-11.6')
    }],
    telecom: [
      msg.get('PID-13.1') ? { system: 'phone', value: msg.get('PID-13.1'), use: 'home' } : undefined,
      msg.get('PID-14.1') ? { system: 'phone', value: msg.get('PID-14.1'), use: 'work' } : undefined
    ],
    deceasedBoolean: msg.get('PID-30') === 'Y' ? true : undefined
  });
}

// Encounter status from the ADT trigger event.
function fhirEncounterStatus(event) {
  return {
    A01: 'in-progress', A02: 'in-progress', A04: 'in-progress', A06: 'in-progress', A07: 'in-progress', A08: 'in-progress',
    A03: 'finished', A05: 'planned', A11: 'entered-in-error', A13: 'in-progress', A38: 'cancelled'
  }[event] || 'unknown';
}

// PV1-2 patient class to the v3 ActCode used by Encounter.class.
function fhirEncounterClass(patientClass) {
  var map = {
    I: ['IMP', 'inpatient encounter'], O: ['AMB', 'ambulatory'], E: ['EMER', 'emergency'],
    P: ['PRENC', 'pre-admission'], R: ['AMB', 'ambulatory'], B: ['OBSENC', 'observation encounter']
  }[patientClass] || ['AMB', 'ambulatory'];
  return { system: FHIR_SYSTEMS.actCode, code: map[0], display: map[1] };
}

function fhirEncounter(msg, patientReference) {
  var ward = msg.get('PV1-3.1'), room = msg.get('PV1-3.2'), bed = msg.get('PV1-3.3');
  var location = [ward, room, bed].filter(function (p) { return p; }).join(' / ');
  return fhirClean({
    resourceType: 'Encounter',
    identifier: [{ system: fhirIdentifierSystem(msg.get('PV1-19.4') || msg.get('PID-3.4'), 'VN'), value: msg.get('PV1-19.1') }],
    status: fhirEncounterStatus(msg.get('MSH-9.2') || msg.get('EVN-1')),
    'class': fhirEncounterClass(msg.get('PV1-2')),
    subject: { reference: patientReference },
    period: { start: fhirDate(msg.get('PV1-44')), end: fhirDate(msg.get('PV1-45')) },
    location: location ? [{ location: { display: location } }] : undefined,
    hospitalization: msg.get('PV1-36') ? { dischargeDisposition: { coding: [{ code: msg.get('PV1-36') }] } } : undefined
  });
}

// OBX-11 result status to Observation.status.
function fhirObservationStatus(code) {
  return { F: 'final', C: 'corrected', P: 'preliminary', R: 'registered', I: 'registered', X: 'cancelled', W: 'entered-in-error' }[code] || 'final';
}

// OBX-8 abnormal flag to the v3 ObservationInterpretation code system (the codes are the same).
function fhirInterpretation(flag) {
  var names = { N: 'Normal', L: 'Low', H: 'High', LL: 'Critical low', HH: 'Critical high', A: 'Abnormal', AA: 'Critical abnormal', LU: 'Significantly low', HU: 'Significantly high' };
  return names[flag] ? [{ coding: [{ system: FHIR_SYSTEMS.interpretation, code: flag, display: names[flag] }] }] : undefined;
}

// "12-16", "<5", ">100" as a FHIR referenceRange.
function fhirReferenceRange(text, unit) {
  if (!text) return undefined;
  var q = function (v) { return { value: parseFloat(v), unit: unit || undefined, system: unit ? FHIR_SYSTEMS.ucum : undefined, code: unit || undefined }; };
  var m = /^\s*([\d.]+)\s*-\s*([\d.]+)\s*$/.exec(text);
  if (m) return [{ low: q(m[1]), high: q(m[2]), text: text }];
  if (/^\s*</.test(text)) return [{ high: q(text.replace(/[^\d.]/g, '')), text: text }];
  if (/^\s*>/.test(text)) return [{ low: q(text.replace(/[^\d.]/g, '')), text: text }];
  return [{ text: text }];
}

// One Observation from the i-th OBX (1-based).
function fhirObservation(msg, i, patientReference) {
  var obx = function (f) { return msg.get('OBX[' + i + ']-' + f); };
  var unit = obx('6.1'), raw = obx('5'), type = obx('2');
  var number = parseFloat(raw);
  var value = {};
  if ((type === 'NM' || type === 'SN') && !isNaN(number)) {
    value.valueQuantity = { value: number, unit: unit || undefined, system: unit ? FHIR_SYSTEMS.ucum : undefined, code: unit || undefined };
  } else if (type === 'CE' || type === 'CWE') {
    value.valueCodeableConcept = { coding: [{ code: obx('5.1'), display: obx('5.2') }], text: obx('5.2') || obx('5.1') };
  } else {
    value.valueString = hl7.unescape(raw);
  }
  var resource = {
    resourceType: 'Observation',
    identifier: [{ system: fhirIdentifierSystem(msg.get('MSH-4'), 'OBX'), value: (msg.get('OBR-3') || msg.get('OBR-2') || msg.get('MSH-10')) + '-' + i }],
    status: fhirObservationStatus(obx('11')),
    category: [{ coding: [{ system: FHIR_SYSTEMS.observationCategory, code: 'laboratory', display: 'Laboratory' }] }],
    code: {
      coding: [{ system: obx('3.3') === 'LN' ? FHIR_SYSTEMS.loinc : undefined, code: obx('3.1'), display: obx('3.2') }],
      text: obx('3.2') || obx('3.1')
    },
    subject: { reference: patientReference },
    effectiveDateTime: fhirDate(obx('14') || msg.get('OBR-7')),
    interpretation: fhirInterpretation(obx('8')),
    referenceRange: fhirReferenceRange(obx('7'), unit)
  };
  for (var k in value) resource[k] = value[k];
  return fhirClean(resource);
}

function fhirObservations(msg, patientReference) {
  var list = [];
  for (var i = 1; i <= msg.count('OBX'); i++) list.push(fhirObservation(msg, i, patientReference));
  return list;
}

function fhirDiagnosticReport(msg, patientReference, observationReferences) {
  var status = { F: 'final', C: 'corrected', P: 'preliminary', R: 'registered', I: 'registered', X: 'cancelled' }[msg.get('OBR-25')] || 'final';
  return fhirClean({
    resourceType: 'DiagnosticReport',
    identifier: [{ system: fhirIdentifierSystem(msg.get('MSH-4'), 'FILL'), value: msg.get('OBR-3') || msg.get('OBR-2') }],
    basedOn: msg.get('OBR-2') ? [{ identifier: { system: fhirIdentifierSystem(msg.get('MSH-4'), 'PLAC'), value: msg.get('OBR-2') } }] : undefined,
    status: status,
    category: [{ coding: [{ system: FHIR_SYSTEMS.diagnosticService, code: msg.get('OBR-24') || 'LAB' }] }],
    code: { coding: [{ code: msg.get('OBR-4.1'), display: msg.get('OBR-4.2') }], text: msg.get('OBR-4.2') || msg.get('OBR-4.1') },
    subject: { reference: patientReference },
    effectiveDateTime: fhirDate(msg.get('OBR-7')),
    issued: fhirDate(msg.get('OBR-22')),
    result: observationReferences.map(function (r) { return { reference: r }; })
  });
}

// A transaction entry. With identifier, the entry is a conditional update (PUT Type?identifier=...), so replays update.
function fhirEntry(resource, fullUrl) {
  var id = resource.identifier && resource.identifier[0];
  var request = id && id.value
    ? { method: 'PUT', url: resource.resourceType + '?identifier=' + encodeURIComponent(id.system + '|' + id.value) }
    : { method: 'POST', url: resource.resourceType };
  return { fullUrl: fullUrl, resource: resource, request: request };
}

function fhirBundle(entries) {
  return { resourceType: 'Bundle', type: 'transaction', entry: entries };
}

// ADT^A01/A02/A03/A04/A08...: Patient and Encounter in one transaction.
function fhirAdtBundle(msg) {
  var patientUrl = 'urn:uuid:' + uuid();
  var patient = fhirPatient(msg);
  var entries = [fhirEntry(patient, patientUrl)];
  if (msg.exists('PV1-2') || msg.exists('PV1-3')) entries.push(fhirEntry(fhirEncounter(msg, patientUrl), 'urn:uuid:' + uuid()));
  return fhirBundle(entries);
}

// ORU^R01: Patient, one Observation per OBX, and a DiagnosticReport pointing at them.
function fhirOruBundle(msg) {
  var patientUrl = 'urn:uuid:' + uuid();
  var entries = [fhirEntry(fhirPatient(msg), patientUrl)];
  var observationUrls = [];
  fhirObservations(msg, patientUrl).forEach(function (o) {
    var url = 'urn:uuid:' + uuid();
    observationUrls.push(url);
    entries.push(fhirEntry(o, url));
  });
  if (msg.exists('OBR-4')) entries.push(fhirEntry(fhirDiagnosticReport(msg, patientUrl, observationUrls), 'urn:uuid:' + uuid()));
  return fhirBundle(entries);
}
