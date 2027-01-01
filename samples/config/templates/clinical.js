// Critical value check against lookups/loinc-critical.csv ("<low|>high").
function isCritical(loinc, value) {
  var rule = lookup('loinc-critical', loinc, null);
  var v = parseFloat(value);
  if (!rule || isNaN(v)) return false;
  var parts = rule.split('|');
  return v < parseFloat(parts[0].substring(1)) || v > parseFloat(parts[1].substring(1));
}
