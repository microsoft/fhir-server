# Authentication
This article goes through the authentication settings for the FHIR server and how to make use of it in development and test scenarios.

## Authentication Settings
The current authentication settings exposed in configuration are the following:
```json
"FhirServer" : {
    "Security": {
        "Enabled":  true,
        "Authentication": {
            "Audience": "fhir-api",
            "Authority": "https://localhost:44348"
        }
    }
}
```
|Element|Description|
|---|---|
|Enabled|Whether or not the server has any security enabled.|
|Authentication:Audience|Identifies the recipient that the token is intended for. In this context it should be set to something representing the FHIR API itself.|
|Authentication:Authority|The issuer of the jwt token.|

## SMART patient context

[Patient-level SMART scopes](https://hl7.org/fhir/smart-app-launch/scopes-and-launch-context.html#patient-specific-scopes)
authorize access for one patient, not for the logged-in practitioner's compartment.
For a token with `patient/` scopes (including the supported legacy forms such as
`patient.all.read`), the authenticated `patient` claim selects the Patient
compartment. Its value must be a single FHIR resource id, not a resource reference
or URL, and must satisfy the server's resource id length policy. Duplicate or
invalid patient claims are rejected with a `400 Bad Request` OperationOutcome.
The patient context must come from the authenticated token, not request headers
or query parameters.

For compatibility, when the `patient` claim is absent, an existing `fhirUser`
(or `extension_fhirUser`) identifying a Patient continues to select that patient's
compartment. A Practitioner identity without a patient context is rejected for
patient scopes, even when `ErrorOnMissingFhirUserClaim` is disabled, unless the
practitioner fallback described below is enabled. A valid
`patient` claim takes precedence over `fhirUser` and does not require that identity
claim to be present. Rejecting previously accepted practitioner fallback or invalid
patient context is an intentional security-related behavior change. `user/` and
`system/` scope behavior is unchanged.

### Practitioner fallback for patient scopes

Some identity providers return the launch patient only in the token response and
cannot add it to the access token. The server then has no patient to bind a
patient scope to. Deployments that must accept such tokens can set
`FhirServer:Security:Authorization:UsePractitionerCompartmentForPatientScopes`
to `true`. The default is `false`.

When the setting is enabled, a token with patient scopes, a Practitioner-valued
`fhirUser` (or `extension_fhirUser`) and no `patient` claim is authorized as if
its scopes were user-level. Access is limited to the practitioner's compartment
and to the resource types, permissions and search restrictions of the scopes.

This grants more than the SMART specification intends for a patient scope: the
application can read every patient in the practitioner's compartment, not only
the patient selected at launch. Enable it only when that is acceptable.

The setting changes nothing else. A valid `patient` claim still selects that
patient's compartment, and a Patient-valued `fhirUser` still selects that patient.
A duplicate or invalid `patient` claim, a missing `fhirUser`, and a `fhirUser` that
is neither a Patient nor a Practitioner are still rejected.

## SMART compartment reference identity

SMART compartment authorization requires references to identify the compartment root on this FHIR server. A relative reference such as `Patient/123` and an absolute reference to the same Patient under this server's FHIR base URL establish the same membership. An absolute reference to a different FHIR base does not establish local compartment membership, even when its resource type and ID match. This applies to searches, direct reads, and conditionally patient-assigned Devices when the SMART Device restriction is enabled.

This follows [FHIR reference identity](https://hl7.org/fhir/R4/references.html#literal). Ordinary reference-search matching is unchanged; compartment authorization additionally requires a local reference.

## Development Identity Provider
For the F5 experience and test environments, an in-process identity provider is included that can act as the authentication provider for the FHIR API. 

### Enabling DevelopmentIdentityProvider
To enable the development identity provider, add the following code to your app configuration:

```csharp
builder.AddDevelopmentAuthEnvironmentIfConfigured(configurationRoot);
```

`configurationRoot` object should had key "TestAuthEnvironment:FilePath" pointing to [TestAuthEnvironment.json](https://github.com/microsoft/fhir-server/blob/main/testauthenvironment.json) location.

The code above, along with the `TestAuthEnvironment.json` file will configure and start the identity provider for use by the FHIR API.

### TestAuthEnvironment.json
The `testauthenvironment.json` file located in the root directory holds the configuration used for the server. **This file is meant only for local and test environments.** The items represented in this file include the roles available for the API as well as users and client applications that have access to the API. During the F5 experience and local testing, the password/secret for both users and client applications is the same as the id of the item. 

### Authenticating using built in IdentityServer
To obtain a token issue the following command.
```
POST /connect/token HTTP/1.1
Host: https://localhost:44348
Content-Type: application/x-www-form-urlencoded

client_id=globalAdminServicePrincipal&client_secret=globalAdminServicePrincipal&grant_type=client_credentials&scope=fhir-api
```

To authenticate with the FHIR API take the `access_token` from the previous command and attach it as an `Authorization` header with the syntax: `Bearer {access_token}`.

Example token response
```json
{
    "access_token": "eyJhbGciOiJSUzI1NiIsImtpZCI6Ijc4YWJlMDM0OGEyNDg4NzU0MmUwOGJjNTg3YWFjY2Q4IiwidHlwIjoiSldUIn0.eyJuYmYiOjE1MjM1NTQ3OTQsImV4cCI6MTUyMzU1ODM5NCwiaXNzIjoiaHR0cDovL2xvY2FsaG9zdDo1MzcyNyIsImF1ZCI6WyJodHRwOi8vbG9jYWxob3N0OjUzNzI3L3Jlc291cmNlcyIsImZoaXItYXBpIl0sImNsaWVudF9pZCI6Imtub3duLWNsaWVudC1pZCIsInNjb3BlIjpbImZoaXItYXBpIl19.pZWIWy3RdDHp5zgcYs8bb9VrxIHXbYu8LolC3YTy6xWsPxMoPUQwbAltYmC6WDXFiDygpsC5ofkGlR4BH0Bt1FMvFWqFYhPcOOKvBqLLc055EHZfTcNcmiUUf4y4KRuQFqWZsH_HrfWwykSGVio2OnYcQvytrbjAi_EzHf2vrHJUHX2JFY4A_F6WpJbQiI1hUVEOd7h1jfmAptWlNGwNRbCF2Wd1Hf_Hodym8mEOKQz21VHdvNJ_B-owPMvLjalV5Nrvpv0yC9Ly5YablrkzB583eHwQNSA7A4ZMm49O8MWv8kUwwF5TF0lJJDyyw3ruqmPWCM-058chenU0rtCsPQ",
    "expires_in": 3600,
    "token_type": "Bearer",
    "scope": "fhir-api"
}
```

Example Authorization header

```
Authorization: Bearer eyJhbGciOiJSUzI1NiIsImtpZCI6Ijc4YWJlMDM0OGEyNDg4NzU0MmUwOGJjNTg3YWFjY2Q4IiwidHlwIjoiSldUIn0.eyJuYmYiOjE1MjM1NTQ3OTQsImV4cCI6MTUyMzU1ODM5NCwiaXNzIjoiaHR0cDovL2xvY2FsaG9zdDo1MzcyNyIsImF1ZCI6WyJodHRwOi8vbG9jYWxob3N0OjUzNzI3L3Jlc291cmNlcyIsImZoaXItYXBpIl0sImNsaWVudF9pZCI6Imtub3duLWNsaWVudC1pZCIsInNjb3BlIjpbImZoaXItYXBpIl19.pZWIWy3RdDHp5zgcYs8bb9VrxIHXbYu8LolC3YTy6xWsPxMoPUQwbAltYmC6WDXFiDygpsC5ofkGlR4BH0Bt1FMvFWqFYhPcOOKvBqLLc055EHZfTcNcmiUUf4y4KRuQFqWZsH_HrfWwykSGVio2OnYcQvytrbjAi_EzHf2vrHJUHX2JFY4A_F6WpJbQiI1hUVEOd7h1jfmAptWlNGwNRbCF2Wd1Hf_Hodym8mEOKQz21VHdvNJ_B-owPMvLjalV5Nrvpv0yC9Ly5YablrkzB583eHwQNSA7A4ZMm49O8MWv8kUwwF5TF0lJJDyyw3ruqmPWCM-058chenU0rtCsPQ
```
