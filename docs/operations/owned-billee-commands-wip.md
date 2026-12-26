# Normal application owned Billee mutations (#164 source-only handoff)

The existing direct personalized Billee mutation entitlement remains unchanged. The replacement normal application HTTP routes reuse the exact existing shared application bearer parser, registered group/resource/subject binding, authoritative BillerHome, and BilleeDirectoryFlow used by reviewed MCP directory operations. No new token issuer, alternate middleware, owner parameter, role, physical Table coordinate, or new direct write capability is introduced.

| Route (POST JSON) | Contract | Outcome |
|---|---|---|
| `/billees/create` | BilleeCreateRequest | create-only chosen ID; exact retry and minimal BilleeMutationReceipt |
| `/billees/update` | BilleeUpdateRequest | complete active profile replacement with observed version |
| `/billees/disable` | BilleeDisableRequest | same durable soft-disable and exact retry; never deletes record/prior invoices |

The normal owner and actor come solely from the verified application bearer; MCP grants and prepopulated host principals are not accepted. Shared strict JSON rejects duplicate/unknown properties and URL inputs, bounded to 8 KiB for these complete profile commands; existing queries retain 4 KiB and depth 3. The command codec has explicit depth 8 for nested typed details and is separately classified in the actual package descriptor; all other strict JSON settings remain unchanged. Same typed domain outcomes and concealed unavailable/foreign data, no-store responses and no notification. No persistence/history behavior changes; no existing grants or prior consumers retired by this source.

This branch is source-only, unpromoted. It requires exact independent review, actual credential-free package/compiled route descriptor, synthetic local storage and HTTP tests, actual normal deployed TEST and explicitly verified client integration before normal release. Historical migration, ordinary scoped-placement activation, legacy grant retirement, and production data/roles remain separately gated. No operation against real users, data, credentials or live settings.
