// COUNTERPART: Hermes.FrontendTestHost/FrontendTestData.cs seeds the data these figures come from. Change one, change
// the other. If they drift, admin/metrics.spec.mjs ("shows the shipment figures") fails; it doesn't pass quietly.
// Every shipment row is dated within the last week, so all of it falls in the Metrics tab's default range.
export const fixtures = {
  shipmentsOpened: 4,
  shipmentsSent: 2,
  documentsAttached: 4,
  documentsFromPiyovi: 1,
  documentsNotRequired: 1,
  // Three of the four finished emails were accepted.
  emailsDelivered: '75%',
  // Packets 1 and 2 were each first sent four hours after they were opened.
  timeToSend: '4 h',
  bySite: { ECD: 3, BPD: 1 },
  byCustomer: { 'Acme Electronics': 2, 'Vertex Assembly': 1, '155001': 1 },
  byDocument: { 'Packing Slip': 2, 'Certificate of Analysis': 2 },
};

/** The guide's sections, in order: [anchor id, heading]. Mirrors Pages/UserGuide.razor. */
export const guideSections = [
  ['overview', 'What Hermes is for'],
  ['access', 'Who can see and do what'],
  ['finding', 'Finding a shipment'],
  ['shipment', 'The shipment screen'],
  ['colours', 'What the colours mean'],
  ['attaching', 'Attaching documents'],
  ['piyovi', 'Getting documents from Piyovi'],
  ['not-required', "When a document isn't needed"],
  ['sending', 'Sending to the customer'],
  ['history', 'Transaction history'],
  ['dashboard', 'The dashboard'],
  ['transactions', 'Searching transactions'],
  ['customers', 'Setting up a customer (Customer Service)'],
  ['bulk-import', 'Importing many customers at once (admins)'],
  ['admin', 'Administration (admins)'],
  ['help', 'Getting help'],
];
