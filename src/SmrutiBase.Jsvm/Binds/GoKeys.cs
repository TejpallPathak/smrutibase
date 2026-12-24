using System.Collections.Frozen;
using SmrutiBase.Jsvm.Runtime;

namespace SmrutiBase.Jsvm.Binds;

/// <summary>
/// The own keys of the bound classes' objects, as goja lists a Go value's: the struct's exported fields in their order (an
/// embedded struct first as a field, then with its own fields), then the methods by their Go names. What
/// <c>Object.keys</c>, <c>for...in</c> and a spread see. tests/probe/keys-js-probe.mjs compares every list with PocketBase's.
/// </summary>
internal static class GoKeys
{
    // The members every request event gets from the embedded *core.RequestEvent, without and with tags().
    const string Request = "badRequestError bindBody blob error fileFS findUploadedFiles flush forbiddenError get getAll html hasSuperuserAuth internalServerError "
        + "isTLS json next noContent notFoundError realIP redirect remoteIP requestInfo set setAll setCookie status stream string tooManyRequestsError unauthorizedError written xml";
    static readonly string s_tagged = Request.Replace(" tooMany", " tags tooMany", StringComparison.Ordinal);

    /// <summary>The keys of <paramref name="c"/>'s objects; none for a list type, a <see cref="JsClass.GoStruct"/> and a type of SmrutiBase's own.</summary>
    public static string[] Of(JsClass c) => c.Keys ??= Find(c);

    static string[] Find(JsClass c)
    {
        if (c.Items is not null || c.GoStruct) return [];
        // two Go types can have one name: the .NET type tells them apart
        if (!s_keys.TryGetValue(c.Name + ":" + c.Type.Name, out var keys) && !s_keys.TryGetValue(c.Name, out keys)) return [];
        var list = keys.Replace("@request", Request, StringComparison.Ordinal).Replace("@tagged", s_tagged, StringComparison.Ordinal).Split(' ');
        return Array.FindAll(list, key =>
        {
            for (var x = c; x is not null; x = x.Parent)
                if (x.Members.Exists(m => m.Name == key)) return !x.Members.Exists(m => m.Name == key && m.Unsupported);
            return false;
        });
    }

    static readonly FrozenDictionary<string, string> s_keys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // the app and its settings
        ["App"] = "app rootCmd auxConcurrentDB auxDB auxDelete auxHasTable auxModelQuery auxNonconcurrentDB auxRunInTransaction auxSave auxSaveNoValidate auxVacuum bootstrap canAccessRecord clearBootstrap collectionQuery concurrentDB context countLogs countRecords createBackup createViewFields cron db dataDir delete deleteAllAuthOriginsByRecord deleteAllExternalAuthsByRecord deleteAllMFAsByRecord deleteAllOTPsByRecord deleteExpiredMFAs deleteExpiredOTPs deleteOldLogs deleteTable deleteView dryRunView encryptionEnv execute expandRecord expandRecords findAllAuthOriginsByCollection findAllAuthOriginsByRecord findAllCollections findAllExternalAuthsByCollection findAllExternalAuthsByRecord findAllMFAsByCollection findAllMFAsByRecord findAllOTPsByCollection findAllOTPsByRecord findAllRecords findAuthOriginById findAuthOriginByRecordAndFingerprint findAuthRecordByEmail findAuthRecordByToken findCachedCollectionByNameOrId findCachedCollectionReferences findCollectionByNameOrId findCollectionReferences findFirstExternalAuthByExpr findFirstRecordByData findFirstRecordByFilter findLogById findMFAById findOTPById findRecordById findRecordByViewFile findRecordsByFilter findRecordsByIds hasTable importCollections importCollectionsByMarshaledJSON isBootstrapped isCollectionNameUnique isDev isTransactional logQuery logger logsStats modelQuery newBackupsFilesystem newFilesystem newMailClient nonconcurrentDB onBackupCreate onBackupRestore onBatchRequest onBootstrap onBootstrapClear onCollectionAfterCreateError onCollectionAfterCreateSuccess onCollectionAfterDeleteError onCollectionAfterDeleteSuccess onCollectionAfterUpdateError onCollectionAfterUpdateSuccess onCollectionCreate onCollectionCreateExecute onCollectionCreateRequest onCollectionDelete onCollectionDeleteExecute onCollectionDeleteRequest onCollectionUpdate onCollectionUpdateExecute onCollectionUpdateRequest onCollectionValidate onCollectionViewRequest onCollectionsImportRequest onCollectionsListRequest onFileDownloadRequest onFileTokenRequest onMailerRecordAuthAlertSend onMailerRecordEmailChangeSend onMailerRecordOTPSend onMailerRecordPasswordResetSend onMailerRecordVerificationSend onMailerSend onModelAfterCreateError onModelAfterCreateSuccess onModelAfterDeleteError onModelAfterDeleteSuccess onModelAfterUpdateError onModelAfterUpdateSuccess onModelCreate onModelCreateExecute onModelDelete onModelDeleteExecute onModelUpdate onModelUpdateExecute onModelValidate onRealtimeConnectRequest onRealtimeMessageSend onRealtimeSubscribeRequest onRecordAfterCreateError onRecordAfterCreateSuccess onRecordAfterDeleteError onRecordAfterDeleteSuccess onRecordAfterUpdateError onRecordAfterUpdateSuccess onRecordAuthRefreshRequest onRecordAuthRequest onRecordAuthWithOAuth2Request onRecordAuthWithOTPRequest onRecordAuthWithPasswordRequest onRecordConfirmEmailChangeRequest onRecordConfirmPasswordResetRequest onRecordConfirmVerificationRequest onRecordCreate onRecordCreateExecute onRecordCreateRequest onRecordDelete onRecordDeleteExecute onRecordDeleteRequest onRecordEnrich onRecordRequestEmailChangeRequest onRecordRequestOTPRequest onRecordRequestPasswordResetRequest onRecordRequestVerificationRequest onRecordUpdate onRecordUpdateExecute onRecordUpdateRequest onRecordValidate onRecordViewRequest onRecordsListRequest onServe onSettingsListRequest onSettingsReload onSettingsUpdateRequest onTerminate recordQuery reloadCachedCollections reloadSettings resetBootstrapState restart restoreBackup runAllMigrations runAppMigrations runInTransaction runSystemMigrations save saveNoValidate saveView settings start store subscriptionsBroker syncRecordTableSchema tableColumns tableIndexes tableInfo truncateCollection txInfo unsafeWithoutHooks vacuum validate withContext",
        ["BaseApp"] = "auxConcurrentDB auxDB auxDelete auxHasTable auxModelQuery auxNonconcurrentDB auxRunInTransaction auxSave auxSaveNoValidate auxVacuum bootstrap canAccessRecord clearBootstrap collectionQuery concurrentDB context countLogs countRecords createBackup createViewFields cron db dataDir delete deleteAllAuthOriginsByRecord deleteAllExternalAuthsByRecord deleteAllMFAsByRecord deleteAllOTPsByRecord deleteExpiredMFAs deleteExpiredOTPs deleteOldLogs deleteTable deleteView dryRunView encryptionEnv expandRecord expandRecords findAllAuthOriginsByCollection findAllAuthOriginsByRecord findAllCollections findAllExternalAuthsByCollection findAllExternalAuthsByRecord findAllMFAsByCollection findAllMFAsByRecord findAllOTPsByCollection findAllOTPsByRecord findAllRecords findAuthOriginById findAuthOriginByRecordAndFingerprint findAuthRecordByEmail findAuthRecordByToken findCachedCollectionByNameOrId findCachedCollectionReferences findCollectionByNameOrId findCollectionReferences findFirstExternalAuthByExpr findFirstRecordByData findFirstRecordByFilter findLogById findMFAById findOTPById findRecordById findRecordByViewFile findRecordsByFilter findRecordsByIds hasTable importCollections importCollectionsByMarshaledJSON isBootstrapped isCollectionNameUnique isDev isTransactional logQuery logger logsStats modelQuery newBackupsFilesystem newFilesystem newMailClient nonconcurrentDB onBackupCreate onBackupRestore onBatchRequest onBootstrap onBootstrapClear onCollectionAfterCreateError onCollectionAfterCreateSuccess onCollectionAfterDeleteError onCollectionAfterDeleteSuccess onCollectionAfterUpdateError onCollectionAfterUpdateSuccess onCollectionCreate onCollectionCreateExecute onCollectionCreateRequest onCollectionDelete onCollectionDeleteExecute onCollectionDeleteRequest onCollectionUpdate onCollectionUpdateExecute onCollectionUpdateRequest onCollectionValidate onCollectionViewRequest onCollectionsImportRequest onCollectionsListRequest onFileDownloadRequest onFileTokenRequest onMailerRecordAuthAlertSend onMailerRecordEmailChangeSend onMailerRecordOTPSend onMailerRecordPasswordResetSend onMailerRecordVerificationSend onMailerSend onModelAfterCreateError onModelAfterCreateSuccess onModelAfterDeleteError onModelAfterDeleteSuccess onModelAfterUpdateError onModelAfterUpdateSuccess onModelCreate onModelCreateExecute onModelDelete onModelDeleteExecute onModelUpdate onModelUpdateExecute onModelValidate onRealtimeConnectRequest onRealtimeMessageSend onRealtimeSubscribeRequest onRecordAfterCreateError onRecordAfterCreateSuccess onRecordAfterDeleteError onRecordAfterDeleteSuccess onRecordAfterUpdateError onRecordAfterUpdateSuccess onRecordAuthRefreshRequest onRecordAuthRequest onRecordAuthWithOAuth2Request onRecordAuthWithOTPRequest onRecordAuthWithPasswordRequest onRecordConfirmEmailChangeRequest onRecordConfirmPasswordResetRequest onRecordConfirmVerificationRequest onRecordCreate onRecordCreateExecute onRecordCreateRequest onRecordDelete onRecordDeleteExecute onRecordDeleteRequest onRecordEnrich onRecordRequestEmailChangeRequest onRecordRequestOTPRequest onRecordRequestPasswordResetRequest onRecordRequestVerificationRequest onRecordUpdate onRecordUpdateExecute onRecordUpdateRequest onRecordValidate onRecordViewRequest onRecordsListRequest onServe onSettingsListRequest onSettingsReload onSettingsUpdateRequest onTerminate recordQuery reloadCachedCollections reloadSettings resetBootstrapState restart restoreBackup runAllMigrations runAppMigrations runInTransaction runSystemMigrations save saveNoValidate saveView settings store subscriptionsBroker syncRecordTableSchema tableColumns tableIndexes tableInfo truncateCollection txInfo unsafeWithoutHooks vacuum validate withContext",
        ["Settings"] = "superuserIPs smtp backups s3 meta rateLimits trustedProxy batch logs clone dbExport isNew lastSavedPK markAsNew markAsNotNew marshalJSON merge pk postScan postValidate string tableName",
        ["SMTPConfig"] = "enabled port host username password authMethod tls localName marshalJSON validate",
        ["S3Config"] = "enabled bucket region endpoint accessKey secret forcePathStyle validate",
        ["BatchConfig"] = "enabled maxRequests timeout maxBodySize validate",
        ["BackupsConfig"] = "cron cronMaxKeep s3 validate",
        ["MetaConfig"] = "accentColor appName appURL senderName senderAddress hideControls validate",
        ["LogsConfig"] = "maxDataSize maxDays minLevel logIP logAuthId validate",
        ["TrustedProxyConfig"] = "headers useLeftmostIP validate",
        ["RateLimitsConfig"] = "rules excludedIPs enabled findRateLimitRule validate",
        ["RateLimitRule"] = "label audience duration maxRequests durationTime string validate",
        ["TxAppInfo"] = "onComplete",
        ["Store"] = "get getAll getOk getOrSet has keys length marshalJSON remove removeAll reset set setFunc setIfLessThanLimit unmarshalJSON values",
        ["Cron"] = "add hasStarted jobs mustAdd remove removeAll setInterval setTimezone start stop total",
        ["Job"] = "expression id marshalJSON run",
        ["Logger"] = "debug debugContext enabled error errorContext handler info infoContext log logAttrs warn warnContext with withGroup",
        ["JSONMap"] = "get marshalJSON scan set string value",
        ["BatchHandler"] = "enabled handle setLevel withAttrs withGroup writeAll",
        ["Broker"] = "chunkedClients clientById clients register totalClients unregister",
        ["Client"] = "channel discard get hasSubscription id isDiscarded send set subscribe subscriptions unset unsubscribe",
        ["Message"] = "name data writeSSE",
        ["Context"] = "deadline done err string value",
        ["ValueContext"] = "context deadline done err string value",
        ["TimeoutContext"] = "context cancel deadline done err value",
        // records and collections
        ["Record"] = "baseModel id baseFilesPath clone collection customData dbExport email emailVisibility expand expandedAll expandedOne fieldsData findFileFieldByFile fresh get getBool getDateTime getFloat getGeoPoint getInt getInt64 getRaw getString getStringSlice getUnsavedFiles getUploadedFiles hide hookTags ignoreEmailVisibility ignoreUnchangedFields isNew isSuperuser lastSavedPK load markAsNew markAsNotNew marshalJSON mergeExpand newAuthToken newEmailChangeToken newFileToken newPasswordResetToken newStaticAuthToken newVerificationToken original pk postScan publicExport refreshTokenKey replaceModifiers set setEmail setEmailVisibility setExpand setIfFieldExists setPassword setRandomPassword setRaw setTokenKey setVerified tableName tokenKey unhide unmarshalJSON unmarshalJSONField validatePassword verified withCustomData",
        ["BaseModel"] = "id isNew lastSavedPK markAsNew markAsNotNew pk postScan",
        ["ExternalAuth"] = "record baseModel id baseFilesPath clone collection collectionRef created customData dbExport email emailVisibility expand expandedAll expandedOne fieldsData findFileFieldByFile fresh get getBool getDateTime getFloat getGeoPoint getInt getInt64 getRaw getString getStringSlice getUnsavedFiles getUploadedFiles hide hookTags ignoreEmailVisibility ignoreUnchangedFields isNew isSuperuser lastSavedPK load markAsNew markAsNotNew marshalJSON mergeExpand newAuthToken newEmailChangeToken newFileToken newPasswordResetToken newStaticAuthToken newVerificationToken original pk postScan preValidate provider providerId proxyRecord publicExport recordRef refreshTokenKey replaceModifiers set setCollectionRef setEmail setEmailVisibility setExpand setIfFieldExists setPassword setProvider setProviderId setProxyRecord setRandomPassword setRaw setRecordRef setTokenKey setVerified tableName tokenKey unhide unmarshalJSON unmarshalJSONField updated validatePassword verified withCustomData",
        ["MFA"] = "record baseModel id baseFilesPath clone collection collectionRef created customData dbExport email emailVisibility expand expandedAll expandedOne fieldsData findFileFieldByFile fresh get getBool getDateTime getFloat getGeoPoint getInt getInt64 getRaw getString getStringSlice getUnsavedFiles getUploadedFiles hasExpired hide hookTags ignoreEmailVisibility ignoreUnchangedFields isNew isSuperuser lastSavedPK load markAsNew markAsNotNew marshalJSON mergeExpand method newAuthToken newEmailChangeToken newFileToken newPasswordResetToken newStaticAuthToken newVerificationToken original pk postScan preValidate proxyRecord publicExport recordRef refreshTokenKey replaceModifiers set setCollectionRef setEmail setEmailVisibility setExpand setIfFieldExists setMethod setPassword setProxyRecord setRandomPassword setRaw setRecordRef setTokenKey setVerified tableName tokenKey unhide unmarshalJSON unmarshalJSONField updated validatePassword verified withCustomData",
        ["OTP"] = "record baseModel id baseFilesPath clone collection collectionRef created customData dbExport email emailVisibility expand expandedAll expandedOne fieldsData findFileFieldByFile fresh get getBool getDateTime getFloat getGeoPoint getInt getInt64 getRaw getString getStringSlice getUnsavedFiles getUploadedFiles hasExpired hide hookTags ignoreEmailVisibility ignoreUnchangedFields isNew isSuperuser lastSavedPK load markAsNew markAsNotNew marshalJSON mergeExpand newAuthToken newEmailChangeToken newFileToken newPasswordResetToken newStaticAuthToken newVerificationToken original pk postScan preValidate proxyRecord publicExport recordRef refreshTokenKey replaceModifiers sentTo set setCollectionRef setEmail setEmailVisibility setExpand setIfFieldExists setPassword setProxyRecord setRandomPassword setRaw setRecordRef setSentTo setTokenKey setVerified tableName tokenKey unhide unmarshalJSON unmarshalJSONField updated validatePassword verified withCustomData",
        ["AuthOrigin"] = "record baseModel id baseFilesPath clone collection collectionRef created customData dbExport email emailVisibility expand expandedAll expandedOne fieldsData findFileFieldByFile fingerprint fresh get getBool getDateTime getFloat getGeoPoint getInt getInt64 getRaw getString getStringSlice getUnsavedFiles getUploadedFiles hide hookTags ignoreEmailVisibility ignoreUnchangedFields isNew isSuperuser lastSavedPK load markAsNew markAsNotNew marshalJSON mergeExpand newAuthToken newEmailChangeToken newFileToken newPasswordResetToken newStaticAuthToken newVerificationToken original pk postScan preValidate proxyRecord publicExport recordRef refreshTokenKey replaceModifiers set setCollectionRef setEmail setEmailVisibility setExpand setFingerprint setIfFieldExists setPassword setProxyRecord setRandomPassword setRaw setRecordRef setTokenKey setVerified tableName tokenKey unhide unmarshalJSON unmarshalJSONField updated validatePassword verified withCustomData",
        ["Collection"] = "baseModel id listRule viewRule createRule updateRule deleteRule rawOptions name type fields indexes created updated system authRule manageRule authAlert oauth2 passwordAuth mfa otp authToken passwordResetToken emailChangeToken verificationToken fileToken verificationTemplate resetPasswordTemplate confirmEmailChangeTemplate viewQuery addIndex baseFilesPath dbExport getIndex integrityChecks isAuth isBase isNew isView lastSavedPK markAsNew markAsNotNew marshalJSON pk postScan removeIndex string tableName unmarshalJSON",
        ["OAuth2Config"] = "providers mappedFields enabled getProviderConfig unmarshalJSON validate",
        ["OAuth2KnownFields"] = "id name username avatarURL",
        ["OAuth2ProviderConfig"] = "pkce name clientId clientSecret authURL tokenURL userInfoURL displayName extra initProvider validate",
        ["PasswordAuthConfig"] = "enabled identityFields validate",
        ["MFAConfig"] = "enabled duration rule durationTime validate",
        ["OTPConfig"] = "enabled duration length emailTemplate durationTime validate",
        ["TokenConfig"] = "secret duration durationTime validate",
        ["AuthAlertConfig"] = "enabled emailTemplate validate",
        ["EmailTemplate"] = "subject body resolve validate",
        ["TextField"] = "name id system hidden presentable help min max pattern autogeneratePattern required primaryKey columnType findSetter getHidden getId getName getSystem intercept prepareValue setHidden setId setName setSystem type validatePlainValue validateSettings validateValue",
        ["NumberField"] = "name id system hidden presentable help min max onlyInt required columnType findSetter getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["BoolField"] = "name id system hidden presentable help required columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["EmailField"] = "name id system hidden presentable help exceptDomains onlyDomains required columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["URLField"] = "name id system hidden presentable help exceptDomains onlyDomains required columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["EditorField"] = "name id system hidden presentable help maxSize convertURLs required calculateMaxBodySize columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["DateField"] = "name id system hidden presentable help min max required columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["AutodateField"] = "name id system hidden presentable onCreate onUpdate columnType findSetter getHidden getId getName getSystem intercept prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["JSONField"] = "name id system hidden presentable help maxSize required calculateMaxBodySize columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["SelectField"] = "name id system hidden presentable help values maxSelect required columnType driverValue findSetter getHidden getId getName getSystem isMultiple prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["FileField"] = "name id system hidden presentable help maxSize maxSelect mimeTypes thumbs protected required calculateMaxBodySize columnType driverValue findGetter findSetter getHidden getId getName getSystem intercept isMultiple prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["RelationField"] = "name id system hidden presentable help collectionId cascadeDelete minSelect maxSelect required columnType driverValue findSetter getHidden getId getName getSystem isMultiple prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["PasswordField"] = "name id system hidden presentable help pattern min max cost required columnType driverValue findGetter findSetter getHidden getId getName getSystem intercept prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["GeoPointField"] = "name id system hidden presentable help required columnType getHidden getId getName getSystem prepareValue setHidden setId setName setSystem type validateSettings validateValue",
        ["DateTime"] = "add addDate after before compare equal isZero marshalJSON scan string sub time unix unmarshalJSON value",
        ["GeoPoint"] = "lon lat asMap scan string value",
        // requests and answers
        ["Request"] = "method url proto protoMajor protoMinor header body getBody contentLength transferEncoding close host form postForm multipartForm trailer remoteAddr requestURI tls cancel response pattern addCookie basicAuth clone context cookie cookies cookiesNamed formFile formValue multipartReader parseForm parseMultipartForm pathValue postFormValue protoAtLeast referer setBasicAuth setPathValue userAgent withContext write writeProxy",
        ["ResponseWriter"] = "responseWriter flush flushError header hijack push readFrom status unwrap write writeHeader written",
        ["HttpResponse"] = "flush flushError header hijack readFrom write writeHeader",
        ["Header"] = "add clone del get set values write writeSubset",
        ["URL"] = "scheme opaque user host path fragment rawQuery rawPath rawFragment forceQuery omitHost appendBinary clone escapedFragment escapedPath hostname isAbs joinPath marshalBinary parse port query redacted requestURI resolveReference string unmarshalBinary",
        ["Userinfo"] = "password string username",
        ["Values"] = "add clone del encode get has set",
        ["RequestInfo"] = "query headers body auth method context clone hasSuperuserAuth",
        ["error"] = "error",
        ["Errors"] = "error filter marshalJSON",
        ["ApiError"] = "data message status error is rawData",
        ["ValidationError"] = "addParam code error message params setCode setMessage setParams",
        ["Handler"] = "func id priority",
        ["Hook"] = "bind bindFunc length trigger unbind unbindAll",
        ["TaggedHook"] = "hook bind bindFunc canTriggerOn length trigger unbind unbindAll",
        ["Router"] = "routerGroup prefix middlewares any bind bindFunc buildMux delete get group head hasRoute options patch post put route search unbind",
        ["RouterGroup"] = "prefix middlewares any bind bindFunc delete get group head hasRoute options patch post put route search unbind",
        ["Route"] = "action method path middlewares bind bindFunc unbind",
        // the database
        ["Builder"] = "addColumn addForeignKey addPrimaryKey alterColumn createIndex createTable createUniqueIndex delete dropColumn dropForeignKey dropIndex dropPrimaryKey dropTable generatePlaceholder insert model newQuery queryBuilder quote quoteSimpleColumnName quoteSimpleTableName renameColumn renameTable select truncateTable unwrap update upsert",
        ["DB"] = "builder fieldMapper tableMapper logFunc perfFunc queryLogFunc execLogFunc addColumn addForeignKey addPrimaryKey alterColumn begin beginTx clone close context createIndex createTable createUniqueIndex db delete driverName dropColumn dropForeignKey dropIndex dropPrimaryKey dropTable generatePlaceholder insert model newQuery queryBuilder quote quoteColumnName quoteSimpleColumnName quoteSimpleTableName quoteTableName renameColumn renameTable select transactional transactionalContext truncateTable unwrap update upsert withContext wrap",
        ["SelectQuery"] = "fieldMapper tableMapper all andBind andGroupBy andHaving andOrderBy andSelect andWhere bind build column context distinct from groupBy having info innerJoin join leftJoin limit model offset one orHaving orWhere orderBy postFragment preFragment rightJoin row rows select selectOption union unionAll where withBuildHook withContext",
        ["Query"] = "fieldMapper lastError logFunc perfFunc queryLogFunc execLogFunc all bind close column context execute one params prepare row rows sql withAllHook withContext withExecHook withOneHook",
        ["ModelQuery"] = "context delete exclude insert update withContext",
        ["QueryBuilder"] = "baseQueryBuilder buildFrom buildGroupBy buildHaving buildJoin buildLimit buildOrderBy buildOrderByAndLimit buildSelect buildUnion buildWhere combineUnion db",
        ["BaseQueryBuilder"] = "buildFrom buildGroupBy buildHaving buildJoin buildLimit buildOrderBy buildOrderByAndLimit buildSelect buildUnion buildWhere combineUnion db",
        ["SqlRows"] = "close columnTypes columns err next nextResultSet scan",
        ["Rows"] = "rows close columnTypes columns err next nextResultSet scan scanMap scanStruct",
        ["Result:DbxResult"] = "locker lastInsertId lock rowsAffected unlock",
        ["Expression"] = "build",
        ["HashExp"] = "build",
        ["LikeExp"] = "like build escape match",
        ["ColumnType"] = "databaseTypeName decimalSize length name nullable scanType",
        ["Type"] = "align assignableTo bits canSeq canSeq2 chanDir comparable convertibleTo elem field fieldAlign fieldByIndex fieldByName fieldByNameFunc fields implements in ins isVariadic key kind len method methodByName methods name numField numIn numMethod numOut out outs overflowComplex overflowFloat overflowInt overflowUint pkgPath size string",
        // events
        ["Event"] = "extra next",
        ["RouterEvent"] = "response request event extra badRequestError bindBody blob error fileFS findUploadedFiles flush forbiddenError get getAll html internalServerError isTLS json next noContent notFoundError redirect remoteIP set setAll setCookie status stream string tooManyRequestsError unauthorizedError written xml",
        ["RequestEvent"] = "app auth event response request @request",
        ["ServeEvent"] = "event extra app router server certManager listener installerFunc uiExtensions startBannerFunc next",
        ["BootstrapEvent"] = "event extra app next",
        ["SettingsReloadEvent"] = "event extra app next",
        ["TerminateEvent"] = "event extra app isRestart next",
        ["BackupEvent"] = "event extra app name exclude next",
        ["ModelEvent"] = "event extra app model type next tags",
        ["ModelErrorEvent"] = "error modelEvent event extra app model type next tags",
        ["RecordEvent"] = "event extra app record type next tags",
        ["RecordErrorEvent"] = "error recordEvent event extra app record type next tags",
        ["CollectionEvent"] = "event extra app collection type next tags",
        ["CollectionErrorEvent"] = "error collectionEvent event extra app collection type next tags",
        ["RecordEnrichEvent"] = "event extra app record requestInfo next tags",
        ["MailerEvent"] = "event extra app mailer message next",
        ["MailerRecordEvent"] = "mailerEvent event extra app mailer message record meta next tags",
        ["RecordRequestEvent"] = "event extra requestEvent app auth collection record @tagged",
        ["RecordsListRequestEvent"] = "event extra requestEvent app auth collection records result @tagged",
        ["Result:RecordsListResult"] = "items page perPage totalItems totalPages",
        ["CollectionsResult"] = "items page perPage totalItems totalPages",
        ["RecordAuthRequestEvent"] = "event extra requestEvent app auth collection record token meta authMethod @tagged",
        ["RecordAuthWithPasswordRequestEvent"] = "event extra requestEvent app auth collection record identity identityField password @tagged",
        ["RecordAuthWithOAuth2RequestEvent"] = "event extra requestEvent app auth collection providerName providerClient record oAuth2User createData isNewRecord @tagged",
        ["AuthUser"] = "expiry rawUser id name username avatarURL accessToken refreshToken email avatarUrl marshalJSON",
        ["RecordAuthRefreshRequestEvent"] = "event extra requestEvent app auth collection record @tagged",
        ["RecordCreateOTPRequestEvent"] = "event extra requestEvent app auth collection record password @tagged",
        ["RecordAuthWithOTPRequestEvent"] = "event extra requestEvent app auth collection record otp @tagged",
        ["RecordEmailFlowRequestEvent"] = "event extra requestEvent app auth collection record @tagged",
        ["RecordRequestEmailChangeRequestEvent"] = "event extra requestEvent app auth collection record newEmail @tagged",
        ["RecordConfirmEmailChangeRequestEvent"] = "event extra requestEvent app auth collection record newEmail @tagged",
        ["CollectionsListRequestEvent"] = "event extra requestEvent app auth collections result @request",
        ["CollectionRequestEvent"] = "event extra requestEvent app auth collection @tagged",
        ["CollectionsImportRequestEvent"] = "event extra requestEvent app auth collectionsData deleteMissing @request",
        ["SettingsListRequestEvent"] = "event extra requestEvent app auth settings @request",
        ["SettingsUpdateRequestEvent"] = "event extra requestEvent app auth oldSettings newSettings @request",
        ["FileTokenRequestEvent"] = "event extra requestEvent app auth record token @tagged",
        ["FileDownloadRequestEvent"] = "event extra requestEvent app auth collection record fileField servedPath servedName thumbError @tagged",
        ["RealtimeConnectRequestEvent"] = "event extra requestEvent app auth client idleTimeout maxTimeout @request",
        ["RealtimeMessageEvent"] = "event extra requestEvent app auth client message @request",
        ["RealtimeSubscribeRequestEvent"] = "event extra requestEvent app auth client subscriptions @request",
        ["BatchRequestEvent"] = "event extra requestEvent app auth batch @request",
        ["InternalRequest"] = "body headers method url validate",
    }.ToFrozenDictionary(StringComparer.Ordinal);
}
