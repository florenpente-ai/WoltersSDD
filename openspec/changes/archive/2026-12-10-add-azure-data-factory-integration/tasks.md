# Tasks

## 1. Document the existing local pipeline

- [x] 1.1 Add the walkthrough and illustrative JSON from the design next to the local pipeline instructions in `README.md`. Verify that the walkthrough covers all ten ADF concepts, uses the existing local API and synthetic fixtures, and labels the JSON as educational material that the real ADF service does not execute locally.
- [x] 1.2 Parse the inline JSON locally and check the array parameter, sequential ForEach, Wait placeholders, and Gold's `Succeeded` dependency against the referenced ADF documentation.

## 2. Verify the documentation

- [x] 2.1 Follow the draft walkthrough against the existing local API using filesystem storage. Verify ordered Silver activity outcomes, blocked Gold after a known failure, committed document rejection, replay with the same Gold snapshot ID, and log correlation.
- [x] 2.2 Verify the change contains only documentation and OpenSpec planning metadata. Confirm the application, the existing test cases and all seven canonical specifications are untouched. Run `openspec validate add-azure-data-factory-integration --strict` and record static JSON and local API evidence.
