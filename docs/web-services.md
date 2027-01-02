# Web services: SOAP and HTTP

Switchboard serves inbound HTTP and SOAP sources on its own port under `/in/<path>` (an HTTP source can also have a port of its own), and calls SOAP services from a destination. There is no SOAP stack behind either side: envelopes are built and read as plain XML, which is all an engine that moves messages needs, and keeps the server free of code generation and WSDL tooling.

## SOAP web service source

```jsonc
{ "type": "soap", "path": "ws/adt", "messageElement": "arg0",
  "username": "north", "password": "${env:ADT_WS_PASSWORD}" }
```

The listener accepts SOAP 1.1 (`text/xml`) and SOAP 1.2 (`application/soap+xml`) envelopes by `POST` or `PUT` and answers in the version of the request. The version is read from the envelope namespace, not from the content type.

| Setting | Default | Meaning |
|---|---|---|
| `path` | | Served at `/in/<path>`. HTTP and SOAP sources share the paths, so two enabled channels cannot use the same one. |
| `messageElement` | none | Local name of the element in the body that carries the message, at any depth. Its text becomes the message, or the XML inside it when it has child elements. Without it the first element in the body is the message, as XML with its namespace declarations. |
| `operation` | `acceptMessage` | Operation named in the WSDL. |
| `namespace` | `urn:switchboard:ws` | Target namespace of the WSDL. |
| `wsdl` | `true` | Serve a WSDL 1.1 document at `/in/<path>?wsdl`, with one document/literal operation bound to SOAP 1.1 and 1.2. |
| `faultOnError` | `true` | Answer with a SOAP Fault when the message errored. The channel's response (for HL7, the `AE` acknowledgement) goes into the fault detail. When `false` the response is returned in a normal reply. |
| `responseXml` | `false` | Put a response that is well-formed XML straight into the body. Otherwise the response is text inside `<{operation}Response><return>`. |
| `apiKey` | none | Callers must send it in `X-Api-Key`. |
| `username`, `password` | none | Callers must send these with HTTP Basic authentication. `${env:NAME}` is allowed in both. |

A request and its reply, with the channel's default response (an ACK generated after every destination ran):

```xml
<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/">
  <s:Body>
    <ws:acceptMessage xmlns:ws="urn:north"><arg0>MSH|^~\&amp;|HIS|NORTH|...&#xD;PID|...</arg0></ws:acceptMessage>
  </s:Body>
</s:Envelope>

<soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/">
  <soap:Body>
    <ns:acceptMessageResponse xmlns:ns="urn:north"><return>MSH|^~\&amp;|EMR|NORTH|...&#xD;MSA|AA|1234&#xD;</return></ns:acceptMessageResponse>
  </soap:Body>
</soap:Envelope>
```

The response element is named after the operation in the request, in its namespace. `respondFrom`, `response` and the postprocessor work as for any source. With `"response": "none"` the listener answers `202 Accepted` with no body, the way a one-way operation is acknowledged.

Faults:

| Situation | Fault | HTTP status |
|---|---|---|
| The request is not XML, not an envelope, has an empty body or lacks `messageElement` | Client (1.1) or Sender (1.2) | 500 for 1.1, 400 for 1.2 |
| The message errored and `faultOnError` is on | Server (1.1) or Receiver (1.2), the error as the fault string | 500 |
| The channel is stopped | Server or Receiver | 503 |
| Missing or wrong credentials | no envelope | 401; wrong Basic credentials also get `WWW-Authenticate: Basic` |

Carriage returns matter in HL7 and XML readers turn a literal one into a line feed. Senders should write segment separators as `&#xD;`; Switchboard does so in every envelope it writes. A message whose separators arrived as line feeds is still parsed, since the HL7 parser accepts either.

The sourceMap holds `connector` (`soap`), `soapVersion` (`1.1` or `1.2`), `soapAction` (the SOAPAction header, or the `action` parameter of a SOAP 1.2 content type), `operation`, `remoteAddress`, `path` and `contentType`. Documents with a DTD are refused, so entity expansion and external references cannot be used against the listener.

The WSDL is protected by the same credentials as the service. Its address is taken from the request, so behind a reverse proxy make sure the proxy passes the original host and scheme.

## SOAP web service destination

```jsonc
{ "type": "soap", "name": "emr", "url": "https://emr.example.org/ws/ResultService",
  "version": "soap11", "soapAction": "urn:north:submitResult",
  "body": "<r:submitResult xmlns:r=\"urn:north\"><r:mrn>${PID-3.1}</r:mrn><r:hl7>${message}</r:hl7></r:submitResult>",
  "authentication": "usernameToken", "username": "switchboard", "password": "${env:EMR_WS_PASSWORD}",
  "responseElement": "return" }
```

| Setting | Default | Meaning |
|---|---|---|
| `url` | | The service endpoint. Templates allowed; values are URL-encoded. |
| `version` | `soap11` | `soap11` or `soap12`. A whole envelope in `body` is sent in its own version. |
| `soapAction` | none | The `SOAPAction` header for 1.1 (always sent, empty when not set), the `action` parameter of the content type for 1.2. Template. |
| `body` | | The content of the SOAP body, or a whole envelope. |
| `header` | none | XML added to the SOAP header. Template. |
| `authentication` | `none` | `basic` sends HTTP Basic credentials; `usernameToken` adds a WS-Security UsernameToken with the password as text. |
| `username`, `password` | | Required with authentication. `${env:NAME}` is allowed in both. |
| `headers` | none | Extra HTTP headers; values are templates. |
| `responseElement` | none | Local name of the response element whose content is stored as the response: its text, or the XML inside it. Without it the whole response envelope is stored. |
| `certificateFingerprint` | none | SHA-256 of the server certificate in hex, colons allowed, for a self-signed certificate. |
| `trustAnyCertificate` | `false` | Skip server certificate checks. Test servers only. |
| `clientCertificatePath`, `clientCertificatePassword` | none | A PKCS#12 file (`.pfx`, `.p12`) with a client certificate and its key, for services that require mutual TLS. |
| `timeoutSeconds` | 30 | As for every destination. |

Placeholders in `body` and `header` are XML-escaped, so a value from the message cannot break the envelope or add markup. `${message}` is the outbound message, escaped, with carriage returns written as `&#xD;`. `${messageXml}` is the one placeholder inserted as it is, for XML channels whose message is the element to send (a leading XML declaration is dropped). Validation checks that the body and header are well-formed XML once the placeholders are filled in.

The response is stored on the destination and is what `respondFrom` returns to the sender and what the response transformer reads, so a response transformer can copy values from the service's answer into maps.

What counts as a failure:

- A SOAP Fault in the response, whatever the HTTP status. The error reads `SOAP fault <code>: <fault string>` and the fault envelope is stored as the response. Server and Receiver faults are retried from the queue; Client, Sender, MustUnderstand and VersionMismatch faults fail the message, because they will fail again.
- Any other 408, 429 or 5xx answer, a timeout or a connection error is retried; another 4xx fails the message.
- A missing `responseElement` in a successful answer fails the message.
- A client certificate that cannot be read is retried, so messages wait while the file is put right.

WS-Security signatures, encryption, timestamps and digest passwords are not supported, nor are MTOM attachments.

## HTTP source responses

The HTTP source can shape its reply from the processed message:

```jsonc
{ "type": "http", "path": "orders", "respondFrom": "postprocessor",
  "responseStatusCode": "${httpStatus}", "responseContentType": "application/json",
  "responseHeaders": { "Location": "/orders/${orderId}" } }
```

`responseStatusCode`, `responseContentType` and the values of `responseHeaders` are templates read after processing, against the message and its maps: a postprocessor can `channelMap.put('httpStatus', '201')`, a step can save a value with `toMap`. A status code that is empty or not between 100 and 599 falls back to 200, or 202 when there is no response; a content type that is not a media type falls back to `text/plain`; a header whose value renders empty is left out. Content-Type, Content-Length, Transfer-Encoding and Connection cannot be set as headers. With `"response": "onReceive"` the reply is sent before processing, so only `${env:NAME}` placeholders are filled in.

Both web sources accept an API key, Basic credentials (`username` with `password` or a PBKDF2 `passwordHash`) or static bearer tokens (`bearerTokens`). Secrets are compared as hashes in constant time. An HTTP source can also listen on a port of its own, with HTTPS; see [connectors.md](connectors.md#http-source).

## From Mirth Connect

The importer converts:

- **Web Service Listener** to a `soap` source at `/in/<service name>`, reading Mirth's default service: operation `acceptMessage` with the message in `arg0`, in Mirth's namespace, so clients generated from Mirth's WSDL keep working once they point at the new address. A custom service class is reported for manual work. Users from the listener, or from the Basic authentication plugin, become `username` and `password`, with the password moved to an environment variable; only the first user is kept.
- **Web Service Sender** to a `soap` destination. The envelope becomes `body` unchanged apart from the message: `${message.encodedData}` becomes `${messageXml}` inside a CDATA section (or in an XML channel) and `${message}` elsewhere. The address comes from the location URI, or from the WSDL URL without `?wsdl`, with a warning to check it. The SOAP version is read from the envelope; SOAPAction, HTTP headers, Basic authentication and the socket timeout are kept. Attachments (MTOM) and headers taken from a map variable are reported.
- **HTTP Listener** to an `http` source on the same port and context path, with its Basic authentication credentials, response status code and response headers. A port given as a Mirth variable cannot be kept; that listener is served under `/in/` with a warning.

See [migrating-from-mirth.md](migrating-from-mirth.md).
