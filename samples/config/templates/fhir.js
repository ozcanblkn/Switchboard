// HL7 v2 -> FHIR R4 helpers shared by every channel.

function fhirGender(code) {
  return { M: 'male', F: 'female', O: 'other', U: 'unknown' }[code] || 'unknown';
}

function fhirPatient(msg) {
  var family = msg.get('PID-5.1');
  var given = [msg.get('PID-5.2'), msg.get('PID-5.3')].filter(function (g) { return g; });
  return {
    resourceType: 'Patient',
    identifier: [{
      system: 'urn:oid:2.16.840.1.113883.19.' + (msg.get('PID-3.4') || 'local'),
      value: msg.get('PID-3.1'),
      type: { coding: [{ system: 'http://terminology.hl7.org/CodeSystem/v2-0203', code: msg.get('PID-3.5') || 'MR' }] }
    }],
    name: [{ family: family, given: given }],
    gender: fhirGender(msg.get('PID-8')),
    birthDate: hl7.toIso(msg.get('PID-7')) || undefined
  };
}
