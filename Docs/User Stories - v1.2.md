# Hermes v1.2 — User Stories

Three changes, driven by feedback on the v1.1 pilot:

1. The customer order number is hard to find on the packet screen.
2. A requirement can only hold one file, but real shipments need several.
3. Configuring a customer one checkbox at a time does not scale to a backlog of them.

## Personas

| Persona | Who they are | Where they work |
|---|---|---|
| **Dana — shipping technician** | Packs and ships the order, has the label in hand. Works at a workstation on the shop floor, often with the customer or a forwarder waiting. | Find a Shipment |
| **Marcus — customer service** | Owns what each customer requires and who receives it. Holds the Hermes_Email_Doc workbook today. | Admin → Customer Requirements |

Both reach Hermes from a domain-joined workstation, so there is no sign-in step. Dana
holds the `User` policy; Marcus holds `Admin`.

---

## Epic 1 — The customer order number is a first-class field

Today the order number appears only in the small grey heading above the packet
(`BPD / 054C8086DEDA484488F0 · 4 June 2021`), run together with the site and the ship
date. The Customer PO sits below it in its own labelled tile. That is backwards: the
order number is the key the packet is filed under and the thing Dana is asked for on the
phone, and it is the harder of the two to read.

### HER-101 — Read the customer order number at a glance

> **As** Dana, **I want** the customer order number shown as its own labelled field
> alongside the Customer PO, **so that** I can read it back to a caller without picking
> it out of a heading.

**Acceptance criteria**

- [ ] The packet detail shows a **Customer order number** tile in the same field row as
      Customer, Ship-to, Customer PO and Order status.
- [ ] It is styled identically to the Customer PO tile — same caption size, same body
      size, same em-dash when absent.
- [ ] It reads first in the row, before Customer PO.
- [ ] The existing heading keeps the site, order number and ship date. This adds a
      reading of the number, it does not move it.
- [ ] The five tiles wrap cleanly at `sm` and `xs` without clipping a value.

### HER-102 — Tell the two numbers apart in a multi-match list

> **As** Dana, **when** a tracking number covers several orders, **I want** the column
> labelled *Customer order* rather than *Order*, **so that** I do not confuse it with the
> Customer PO column beside it.

**Acceptance criteria**

- [ ] The match table column header reads **Customer order**.
- [ ] The Customer PO column is unchanged and still sits beside it.

### Notes

The value is `ShipmentEvent.OrderNumber`, which is `co_num` from `IND_st_hdr_msts` and is
what `SLCoAlls` is joined on. On **sl10-dev-db the values are scrambled** and look like
`054C8086DEDA484488F0` rather than `MS14157580`; that is dev data, not a defect, and it
is why dev shipments frequently show *unresolved*.

---

## Epic 2 — Several documents per required document

A requirement is one row on the checklist, and today it holds exactly one file —
`UX_ShipmentDocument_OnePerType` enforces it, and uploading a second file soft-deletes
the first. That is wrong for the real cases:

- A certificate of conformance that runs to several scanned sheets.
- One commercial invoice per pallet on a consolidated shipment.
- A packing slip plus the signed proof of delivery that belongs with it.

Dana currently works around it by merging PDFs by hand or by picking one and dropping the
rest, which is exactly the loss of paperwork Hermes exists to prevent.

### HER-201 — Attach more than one file to a requirement

> **As** Dana, **I want** to attach several files to one required document, **so that** a
> multi-page certificate or a per-pallet invoice arrives complete.

**Acceptance criteria**

- [ ] Uploading against a requirement that already has a file **adds** to it. Nothing is
      soft-deleted as a side effect.
- [ ] Several files can be selected in one go from the file picker.
- [ ] Every attached file is listed on the row with its name, size, who uploaded it and
      when.
- [ ] Each file has its own preview, download and remove control.
- [ ] A requirement counts as supplied when it has **at least one** live file, so
      *complete* keeps its current meaning.
- [ ] The supplied/required count on the header still counts requirements, not files.

### HER-202 — See how many files a requirement holds

> **As** Dana, **I want** the row to show the number of files it holds, **so that** I can
> tell a four-page certificate from one where three pages failed to upload.

**Acceptance criteria**

- [ ] A row with more than one file shows the count.
- [ ] A row with no files still reads *not supplied*.

### HER-203 — Replace one file without losing the audit trail

> **As** Dana, **when** I scanned a page crooked, **I want** to replace that one file,
> **so that** the others on the requirement are untouched and the bad scan stays
> traceable.

**Acceptance criteria**

- [ ] Replace is offered per file, not per requirement.
- [ ] The replaced file is soft-deleted, keeps its file on disk, and its
      `ReplacedByDocumentId` points at the new row.
- [ ] Other files on the same requirement are unaffected.

### HER-204 — Do not attach the same file twice

> **As** Dana, **I want** Hermes to refuse a file I have already attached to this
> requirement, **so that** a double-click does not send the customer the same page twice.

**Acceptance criteria**

- [ ] An upload whose content hash matches a live file on the same requirement is
      refused with a message naming the existing file.
- [ ] The same content under a different requirement is allowed — a document can
      legitimately serve two purposes.
- [ ] The refusal is a returned result, not an exception, consistent with the other
      upload validations.

### Notes — schema

`UX_ShipmentDocument_OnePerType` has to go, replaced by a non-unique index on the same
columns. That is a **v1.2 script**; the runtime account holds no DDL rights, so it is run
by a DBA ahead of the deployment, like v1.1.

---

## Epic 3 — Bulk configuration by CSV

Marcus holds the Hermes_Email_Doc workbook: hundreds of customer / ship-to / site
combinations, each with its documents and its recipients. The Admin screen configures one
scope at a time, at roughly a dozen clicks per scope. The backlog will not be cleared that
way, and the workbook is already the source of truth.

### HER-301 — Load many customers from one file

> **As** Marcus, **I want** to upload a CSV of customer requirements and recipients, **so
> that** I can configure a hundred scopes in one pass instead of a hundred visits to the
> screen.

**Acceptance criteria**

- [ ] The Admin section has a **Bulk import** tab.
- [ ] Columns: `CustNum`, `CustSeq`, `SiteRef`, `DocumentCode`, `Required`, `Email`,
      `RecipientType`.
- [ ] Columns are matched **by header name**, case-insensitively, in any order. Common
      aliases are accepted (`Customer`, `ShipTo`, `Site`, `Document`, `Recipient`).
- [ ] Blank `CustSeq` means every ship-to; blank `SiteRef` means every site — the same
      meaning `null` already carries, and the same meaning the screen gives a blank box.
- [ ] `Required` accepts `Y`/`N`, `Yes`/`No`, `True`/`False`, `1`/`0`. Blank is
      required.
- [ ] `RecipientType` accepts `To`, `CC`, `BCC`. Blank is `To`.
- [ ] A row with a `DocumentCode` and no `Email` configures the requirement alone.
- [ ] A row with an `Email` and no `DocumentCode` adds a recipient who receives **every**
      document — the `NULL DocumentTypeId` case, and the workbook's *"Email all Shipping
      Docs, cert, & invoice to:"* attribute.
- [ ] Quoted fields, embedded commas and CRLF line endings parse correctly.

### HER-302 — See what will change before it changes

> **As** Marcus, **I want** to review the effect of a file before applying it, **so that**
> a typo in a customer number does not silently create configuration nobody asked for.

**Acceptance criteria**

- [ ] Uploading a file **previews**; it does not write.
- [ ] The preview reports, per row: new requirement, updated requirement, unchanged, new
      recipient, reactivated recipient, or unchanged recipient.
- [ ] The preview reports each error with its **line number** and what is wrong.
- [ ] **Apply is blocked while any row is in error.** Fix the file and upload it again —
      a half-applied file is worse than a rejected one.
- [ ] Applying is a single transaction: all of it lands, or none of it does.
- [ ] A summary states exactly what was written.

### HER-303 — Re-run a file safely

> **As** Marcus, **I want** to re-upload a corrected file without it undoing my other
> work, **so that** I can iterate on the workbook export without fear.

**Acceptance criteria**

- [ ] Import is **upsert**. A row that matches existing configuration updates it; a row
      that does not, creates it.
- [ ] **Nothing is ever deactivated implicitly.** Configuration the file does not mention
      is left exactly as it was.
- [ ] Applying the same file twice reports everything as unchanged the second time, and
      writes nothing.
- [ ] A recipient previously removed and then listed in the file is reactivated, matching
      what the Add recipient dialog already does.
- [ ] Removing a document or a recipient stays a deliberate act on the Admin screen.

### HER-304 — Start from a template

> **As** Marcus, **I want** to download a template CSV, **so that** I do not have to
> reconstruct the header row from documentation.

**Acceptance criteria**

- [ ] A **Download template** link on the Bulk import tab returns a CSV with the header
      row and a few commented example rows.
- [ ] It lists the document codes currently in the catalogue, so codes do not have to be
      guessed.
- [ ] The endpoint requires the `Admin` policy.

### HER-305 — Reject a file that would fail anyway

> **As** Marcus, **I want** unknown document codes and malformed rows caught at preview,
> **so that** I find out at my desk rather than from a technician a week later.

**Acceptance criteria**

- [ ] An unknown or inactive `DocumentCode` is an error naming the code and the line.
- [ ] A non-numeric `CustSeq` is an error.
- [ ] A missing `CustNum` is an error.
- [ ] A row with neither `DocumentCode` nor `Email` is an error — it asks for nothing.
- [ ] An unparseable `Required` or `RecipientType` value is an error naming the value.
- [ ] A file with no recognisable header row is rejected with an explanation rather than
      being read as data.

---

## Out of scope for v1.2

- **Distribution.** Sending the packet is still the next epic. These stories change what
  is attached and what is configured, not what is sent.
- **Deleting configuration by CSV.** Deliberately excluded — see HER-303.
- **Editing the document-type catalogue by CSV.** Codes must already exist; the
  catalogue is a controlled list.
- **Merging multiple files into one PDF at send time.** Attachments stay separate files.
  Worth revisiting once distribution exists and attachment size becomes real.
- **Re-keying dev's scrambled order numbers.** HER-101 displays what Syteline returns.
