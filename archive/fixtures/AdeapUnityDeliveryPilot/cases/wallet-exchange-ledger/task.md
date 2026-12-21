Repair voucher checkout for an in-game coin economy. Change only Assets/Scripts/CoinPurse.cs and Assets/Scripts/VoucherBook.cs. Preserve their public API. The read-only integration component is already wired to these APIs and must remain unchanged.

In CoinPurse, Configure accepts only a positive capacity and an opening balance from zero through that capacity inclusive. An accepted Configure replaces both values. An invalid Configure leaves both unchanged. Before any accepted Configure, spending fails. TrySpend accepts only a strictly positive amount no greater than the current balance and deducts exactly that amount. Rejected spends are inert.

In VoucherBook, a voucher is eligible only if its ID is positive, its price is an integer from 1 through 6 inclusive, and its ID has never been redeemed. CanRedeem checks eligibility without changing any state. RecordRedeemed validates the same rule and consumes the ID only on success. UsedCount counts accepted IDs.

The host runs the public Unity checks on the integrated result. Report changes and checks accurately.
