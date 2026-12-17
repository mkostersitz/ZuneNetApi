# Commerce: account pages

`commerce.zune.net`, all `POST`, XML in the namespace
`http://schemas.zune.net/commerce/2009/01`, authenticated with
`Authorization: WLID1.0 t={ticket}&p=`. Paths are
`/{locale}/account/{action}` or `/{version}/{locale}/account/{action}`, with
`?format=xml` on some calls. Bodies are sent as
`application/x-www-form-urlencoded` or `text/xml` but are XML either way.

Code: `Zune.Net.Commerce/Controllers/AccountController.cs`.

## account/signin

See [post-sign-in.md](post-sign-in.md).

## account/balances

`BalancesResponse/Balances` with `PointsBalance`, `SongCreditBalance`,
`SongCreditRenewalDate`. Now the member's stored balance (it used to be a fixed
8000 for everyone). See [commerce-billing.md](commerce-billing.md).

## account/user (Contact Information)

Request: `<GetUserRequest xmlns="http://schemas.zune.net/commerce/2009/01"/>`.

An **empty `GetUserResponse` makes the Contact Information page fail with
`C00D11CD` (`80004005`)**. The page works when the response holds a `User`
(*confirmed* with the real client, commit 18391db):

```xml
<GetUserResponse xmlns="http://schemas.zune.net/commerce/2009/01">
  <User>
    <Locale>en-US</Locale>
    <CountryCode>US</CountryCode>
    <ContactInfo>
      <FirstName/> <LastName/>
      <Address>
        <Street1/> <Street2/> <City/> <District/> <State/> <PostalCode/>
      </Address>
      <Phone/> <Mobile/>
    </ContactInfo>
    <BirthDate/>
    <Email/>
    <Tag>{zuneTag}</Tag>
    <NewsLetter>
      <EmailFormat>Html</EmailFormat>
      <ZuneEmailFlag>false</ZuneEmailFlag>
      <ZunePartnerEmailFlag>false</ZunePartnerEmailFlag>
    </NewsLetter>
  </User>
</GetUserResponse>
```

The element names came from strings in the client, since no reference survived.
The client accepts this layout; whether every element is in its original place
is *from the binary*. An empty `BirthDate` has not caused trouble so far.

## account/update

Saving Contact Information posts an `UpdateUserRequest` holding a `User` in the
same shape. We store the fields on the member and answer an empty
`UpdateUserResponse` (*confirmed*).

## account/updatenewsletter, account/updateprivacysettings

`UpdateNewsLetter` carries a `NewsLetter` element (stored). Privacy settings are
accepted and not stored yet; answers are empty `UpdateNewsLetterResponse` and
`UpdatePrivacySettingResponse`.

## Open questions

- The privacy settings request's fields, so they can be stored and returned.
- Whether `User` has elements we don't send that some page needs.
