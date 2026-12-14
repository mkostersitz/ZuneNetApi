# Commerce: billing

`commerce.zune.net/{locale}/billing/{action}` (also with a `/{version}` prefix),
all `POST`, XML in `http://schemas.zune.net/commerce/2009/01`. Nothing on this
server charges anything: cards are accepted only so the wizards complete, and
purchases are simulated.

Code: `Zune.Net.Commerce/Controllers/BillingController.cs`.

## Credit cards

### billing/getcreditcards

Account > Billing lists saved cards. Answer:

```xml
<GetCreditCardResponse xmlns="http://schemas.zune.net/commerce/2009/01">
  <CreditCards>
    <ZuneCreditCard>
      <PaymentId>{guid}</PaymentId>
      <CardType>MasterCard</CardType>
      <AccountHolderName/>
      <AccountNumber>************{last4}</AccountNumber>
      <ExpirationDate>{yyyy-mm-dd}T00:00:00</ExpirationDate>
      <Address><Street1/><Street2/><City/><District/><State/><PostalCode/></Address>
      <PhoneNumber/>
    </ZuneCreditCard>
  </CreditCards>
</GetCreditCardResponse>
```

An empty `CreditCards` is fine (*confirmed*); the list with a stored card is
*guess* for the element names inside `ZuneCreditCard`.

### billing/GetKey

Before sending a card, the add-card wizard fetches an RSA public key:

```xml
<GetKeyRequest xmlns:i="http://www.w3.org/2001/XMLSchema-instance"
               xmlns="http://schemas.zune.net/commerce/2009/01">
  <KeyIdentifier>1</KeyIdentifier>
</GetKeyRequest>
```

What the client does with the answer (*confirmed*, found by disassembling
`ZuneService.dll` and then tracing its `CryptImportKey` call in the running
client, commits 1325a14, 107f3c3, b9bc354):

1. It takes the **text of the response**, apparently all of it, not only the
   `PublicKey` element. An extra `KeyIdentifier` element in the response ended
   up glued to the key, so send **only `PublicKey`**.
2. It **skips the first 44 characters**. Microsoft's key must have started with
   a 44-character header (probably a key id); a bare key loses its own header and
   `CryptImportKey` fails with `NTE_BAD_VER` `0x80090007`.
3. It decodes the rest as **hex, two digits per byte** (not base64; base64 also
   gave `0x80090007`).
4. It imports the bytes as a CryptoAPI **`PUBLICKEYBLOB`** into a
   `PROV_RSA_AES` context: `06 02 0000`, `CALG_RSA_KEYX` (`0x0000a400`),
   `RSA1`, bit length, public exponent, modulus, all little-endian.
5. The client **caches the key in memory**. After changing GetKey, restart Zune
   fully or it keeps using the old one and sends no new GetKey.

What we send:

```xml
<GetKeyResponse xmlns="http://schemas.zune.net/commerce/2009/01">
  <PublicKey>{44-char prefix}{hex PUBLICKEYBLOB of a 2048-bit key}</PublicKey>
</GetKeyResponse>
```

The prefix is our own: hex of the ASCII text `ZUNESERVERCARD01` (32 characters)
followed by `540004000000`. The client copies these 44 characters to the start
of each encrypted field it sends back (see below). Microsoft's original value is
unknown. The RSA key is generated at start-up and kept only in memory.

When this works the wizard shows its "thank you" page and then posts the card.

### billing/addcreditcardex (and addcreditcard)

```xml
<AddCreditCardExRequest xmlns:i="http://www.w3.org/2001/XMLSchema-instance"
                        xmlns="http://schemas.zune.net/commerce/2009/01">
  <CreditCard>
    <AccountHolderName/>
    <AccountNumber>{encrypted, hex}</AccountNumber>
    <Address>
      <City/> <District/> <PostalCode/> <State/> <Street1/> <Street2/>
    </Address>
    <CardType>MasterCard</CardType>
    <CcvNumber>{encrypted, hex}</CcvNumber>
    <ExpirationDate>{yyyy-mm-dd}T00:00:00</ExpirationDate>
    <ParentPhone/>
  </CreditCard>
</AddCreditCardExRequest>
```

`AccountNumber` and `CcvNumber` are each hex text with this layout
(*confirmed* by decrypting a test card):

| Part | Content |
| --- | --- |
| 44 characters | The GetKey prefix, echoed. |
| `uint32` LE | `2` in the one capture we have (meaning unknown; a format version or part count). |
| `uint32` LE | Length of the SIMPLEBLOB that follows (268 for a 2048-bit key). |
| SIMPLEBLOB | `01 02 0000`, `CALG_AES_192` (`0x660f`), `CALG_RSA_KEYX`, then the AES session key encrypted with our RSA key: PKCS#1 v1.5, **little-endian** (reverse before decrypting). |
| `uint32` LE | Length of the ciphertext. |
| ciphertext | AES-192-CBC, **zero IV**, PKCS#7, of the **UTF-16LE** digits. |

The server decrypts the number in memory only to keep the **last four digits**.
The full number and the security code are thrown away; it stores card type,
holder name, expiry, billing address and last four. Answer:

```xml
<AddCreditCardExResponse xmlns="http://schemas.zune.net/commerce/2009/01">
  <PaymentInstrumentID>{new guid}</PaymentInstrumentID>
</AddCreditCardExResponse>
```

`validatecreditcard(ex)` get empty responses.

## Points bundles

### billing/enumeratepointsbundles

`EnumeratePointsBundlesResponse` with one `PointsBundleOffer` per bundle:
`OfferId`, `OfferName`, `NumPoints`, `WholePrice`, `FractionalPrice`,
`PriceText`, `TaxType`, `IsTrial`, `UserIsSubscribed`... We offer 400, 800,
1600, 4000 and 6000 points at 80 points per US dollar.

**The client parses `OfferId` as a number** (*confirmed*): a GUID offer id came
back in the purchase request as `82`, its leading digits. Our offer ids are the
point counts.

### billing/purchasepointsbundle

```xml
<BillingPurchaseRequest xmlns:i="http://www.w3.org/2001/XMLSchema-instance"
                        xmlns="http://schemas.zune.net/commerce/2009/01">
  <Offer>
    <ExpectedPrice><Amount i:nil="true"/><Currency i:nil="true"/></ExpectedPrice>
    <OfferID>{offer id}</OfferID>
  </Offer>
  <PaymentInfo>
    <PaymentInstrumentID>{PaymentInstrumentID from addcreditcardex}</PaymentInstrumentID>
    <PaymentType>CreditCard</PaymentType>
    <Token/>
  </PaymentInfo>
</BillingPurchaseRequest>
```

We add the points to the member's `PointsBalance`, record the purchase, and
answer with the element name found in `ZuneService.dll`:

```xml
<billingPurchaseResponse xmlns="http://schemas.zune.net/commerce/2009/01">
  <TransactionID>{guid}</TransactionID>
  <Balances><PointsBalance>…</PointsBalance><SongCreditBalance>…</SongCreditBalance></Balances>
</billingPurchaseResponse>
```

The client accepts this and shows the new balance (*confirmed*, commit
1de3be1). Balances start at 0 for each account.

### billing/purchasehistory

Atom feed. The Zune software asks for one media type at a time
(`?mediaTypeOrCategory=Track`, `Video`, `Movie`...), never for points, so
points purchases are only listed when no type (or `PointsBundle`) is asked for.
Real purchase history (tracks, albums) is still a stub.

### billing/enumeratesubscriptionoffers

Zune Pass offers: empty `EnumerateSubscriptionsResponse`.

## Open questions

- Microsoft's real 44-character key prefix and what the `2` after it means.
- Error responses for a declined card or failed purchase.
- Buying tracks and albums with points (purchase, download, licence) is not
  built.
