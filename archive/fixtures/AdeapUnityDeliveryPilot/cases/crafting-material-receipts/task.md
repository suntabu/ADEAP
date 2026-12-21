Repair material spending and duplicate-safe crafting receipts for a Unity workshop. Change only Assets/Scripts/MaterialBank.cs and Assets/Scripts/CraftReceiptBook.cs. Preserve the public APIs. The read-only integration component is already wired to these APIs. Only the two named modules may be modified.

MaterialBank tracks inventory by material ID. SetStock accepts only positive material IDs and nonnegative amounts. Unknown material stock is zero. TrySpend requires a nonempty recipe with positive IDs and amounts per batch and a positive batch count. Validate all multiplied requirements against stock before spending any material. If any is invalid or unavailable, leave every stock amount unchanged. On success subtract the requested amount from each material.

CraftReceiptBook.BeginWorkshop accepts a strictly increasing positive workshop ID and resets product counts and receipt IDs only on success. CanIssue is non-mutating and true only for a positive unused receipt ID in the active workshop. TryIssue also requires a positive product ID and quantity. Add the quantity exactly once per receipt ID across all products within that workshop. A rejection never consumes the ID or alters totals. Unknown products return zero. Accepted totals fit in Int32.

Use the available public Unity checks where useful and report their actual result.
