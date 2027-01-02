# Data types and batch processing

A channel's `dataType` says how received content is parsed, and with that, which paths filters, transformer steps, metadata columns, `${...}` templates and scripts use to read and write it.

| `dataType` | Paths | `msg` in scripts |
|---|---|---|
| `hl7v2` (default) | `PID-5.1`, `OBX[2]-5`, `PID-3[2].1` | path API: `get`, `set`, `exists`, `count`, `segments`, `addSegment`, `removeSegment` |
| `json` | `patient.ids[0].value` | a plain object |
| `xml` | XPath: `/order/patient/@mrn` | `get` and `set` by XPath |
| `raw` | any name reads and writes the whole text | a string |
| `delimited` | `row[2].name`, `row[2].3`, `row[2]`, `name` | `get`, `set`, `exists`, `count`, `columns`, `toJson` |
| `x12` | `NM1[2]-03`, `CLM-05-1`, `ISA-06`, `SE` | `get`, `set`, `exists`, `count`, `segments`, `segmentNames` |

A destination can set `outboundDataType` when it sends something else, for example JSON built in a script and assigned to `tmp`.

## Delimited text

CSV, tab-separated and pipe-separated extracts. The format is set once per channel:

```jsonc
"dataType": "delimited",
"delimited": {
  "columnSeparator": ",",      // default ","
  "recordSeparator": "\\n",    // default line feed; CRLF files are read too
  "quote": "\"",               // default "; "" turns quoting off
  "header": true,              // the first record holds the column names
  "columnNames": []            // names to use instead of, or without, a header row
}
```

`\t`, `\n` and `\r` typed as two characters mean tab, line feed and carriage return, so the separators can be entered in the console form. A value that contains a separator, a line break or the quote character is enclosed in quotes, and a quote inside it is written twice (`"Roe ""JR"""`). A quote that is never closed makes the message fail to parse, because otherwise the rest of the payload would silently become one value.

Records and columns are numbered from 1, and the header row is not a record:

| Path | Reads |
|---|---|
| `row[2].name` | column `name` of the second record |
| `row[2].3` | third column of the second record |
| `row[2]` | the whole second record, as delimited text |
| `name`, `3`, `row.name` | the first record, which is what a message split into one record per message needs |

Setting a value in a record that does not exist yet adds empty records up to it; setting an unknown column name is an error, since there is no column to put it in. Content that no step has changed is stored and sent exactly as it came in, line endings and quoting included. After a change the records are written again with the channel's separators, quoting only where needed, and with the line endings the message came with.

`msg.toJson()` returns the records as objects keyed by column name, or as arrays when the columns have no names:

```js
// destination transformer: send the records to a JSON API
tmp = msg.toJson();                      // [{ "mrn": "MRN1", "name": "Doe, Jane", "ward": "ICU" }, ...]
```

## X12

The element separator, component separator and segment terminator are read from the ISA segment, so an interchange that uses `|`, `>` and `'` works the same as one that uses `*`, `:` and `~`. A line break after each terminator is kept.

| Path | Reads |
|---|---|
| `NM1[2]-03` | element 3 of the second NM1 segment |
| `CLM-05-1` or `CLM-05.1` | component 1 of element 5 of the first CLM |
| `ISA-06` | the sender id, padding included |
| `SE` | the whole segment, without its terminator |

Element and component numbers may be written with or without a leading zero. Setting an element past the end of a segment adds empty elements; setting a segment that does not exist is an error. The message browser shows the type as `X12 837` (from ST-01) and the interchange control number (ISA-13) as the control id.

This is a reader and writer, not a validator: envelope counts, control numbers and the fixed width of ISA are left as they are, and no implementation guide is checked. Untouched content is stored and sent exactly as received.

## Masking

Delimited and X12 content cannot be masked field by field, so a role that sees masked content sees `***` instead of the whole message. See [data-protection.md](data-protection.md).

## Batch processing

A source can split one received payload into several messages before anything is stored:

```jsonc
"source": {
  "type": "http", "path": "census",
  "batch": { "split": "delimited" }
}
```

| `split` | One message per | Notes |
|---|---|---|
| `hl7` | MSH segment | FHS, BHS, BTS and FTS envelope segments are dropped |
| `jsonArray` | array element | the document itself, or the array at `path` (`entries`, `bundle.items`); an element that is a JSON string becomes that text, so an array of HL7 messages splits into the messages |
| `delimited` | record | uses the channel's `delimited` settings; with `header: true` every part starts with the header row. Parts are cut from the original text, so quoting is kept |
| `x12` | transaction set (ST to SE) | each part is a complete interchange: the original ISA and GS, the set, then GE and IEA with their counts set to 1 and the control numbers kept |
| `script` | element of the returned array | `code` gets the payload as `message` and returns an array of strings (objects are sent as JSON); `code` runs with the same limits as every other script |

Every part is stored and processed as a message of its own, one after the other, so parts keep their order in every destination queue. Each part carries the same `batchId`, in its metadata (searchable with `meta.batchId=...`, and shown as a column in the message browser) and in its sourceMap, together with `batchIndex` (from 0) and `batchSize`. The preprocessor runs on each part.

The sender gets one response for the whole payload: the first failed part's response, or else the last part's. A payload that cannot be split (not JSON, no array at the path, an X12 set without SE, a script that throws) is stored whole as one message with the error, so nothing is dropped without a trace. Reprocessing a part runs that part again; it is not split a second time.

The file, SFTP, FTP and S3 readers split HL7 batch files on their own with `splitBatch` (on by default). When a source has a `batch` setting, that setting does the splitting and `splitBatch` is ignored. The test bench runs the message you give it as one message, without splitting.
