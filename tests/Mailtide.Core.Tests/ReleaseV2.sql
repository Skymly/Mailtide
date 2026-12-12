-- sqlite_schema and synthetic rows generated with the v0.2.0 Core, plus one additional Account.
CREATE TABLE "Accounts" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Accounts" PRIMARY KEY,
    "DisplayName" TEXT NOT NULL,
    "EmailAddress" TEXT NOT NULL,
    "ImapHost" TEXT NOT NULL,
    "ImapPort" INTEGER NOT NULL,
    "SmtpHost" TEXT NOT NULL,
    "SmtpPort" INTEGER NOT NULL,
    "CredentialKind" TEXT NOT NULL,
    "CredentialHandle" TEXT NOT NULL,
    "OAuthProvider" TEXT NULL,
    "OAuthAuthority" TEXT NULL,
    "OAuthClientId" TEXT NULL
);
CREATE TABLE "Attachments" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Attachments" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "MessageId" TEXT NOT NULL,
    "FileName" TEXT NOT NULL,
    "ContentType" TEXT NOT NULL,
    "BlobRelativePath" TEXT NOT NULL,
    "ContentId" TEXT NULL
);
CREATE TABLE "DraftAttachments" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_DraftAttachments" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "DraftId" TEXT NOT NULL,
    "FileName" TEXT NOT NULL,
    "ContentType" TEXT NOT NULL,
    "BlobRelativePath" TEXT NOT NULL
);
CREATE TABLE "Drafts" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Drafts" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "ToAddresses" TEXT NOT NULL,
    "CcAddresses" TEXT NOT NULL,
    "BccAddresses" TEXT NOT NULL,
    "Subject" TEXT NOT NULL,
    "BodyText" TEXT NOT NULL,
    "BodyHtml" TEXT NULL,
    "InReplyTo" TEXT NULL,
    "ReferencesJson" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL
);
CREATE TABLE "Mailboxes" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Mailboxes" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "Path" TEXT NOT NULL,
    "Role" TEXT NULL,
    "UidValidity" INTEGER NOT NULL
);
CREATE TABLE "Messages" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Messages" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "MailboxId" TEXT NOT NULL,
    "RemoteId" TEXT NOT NULL,
    "Subject" TEXT NOT NULL,
    "FromAddress" TEXT NOT NULL,
    "ReceivedAt" TEXT NOT NULL,
    "IsRead" INTEGER NOT NULL,
    "IsFlagged" INTEGER NOT NULL,
    "BodyText" TEXT NOT NULL,
    "BodyHtml" TEXT NULL,
    "ToAddresses" TEXT NOT NULL,
    "CcAddresses" TEXT NOT NULL,
    "InternetMessageId" TEXT NULL,
    "ReferencesJson" TEXT NOT NULL
);
CREATE TABLE "OutboxAttachments" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxAttachments" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "OutboxItemId" TEXT NOT NULL,
    "FileName" TEXT NOT NULL,
    "ContentType" TEXT NOT NULL,
    "BlobRelativePath" TEXT NOT NULL
);
CREATE TABLE "OutboxItems" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxItems" PRIMARY KEY,
    "AccountId" TEXT NOT NULL,
    "ToAddresses" TEXT NOT NULL,
    "CcAddresses" TEXT NOT NULL,
    "BccAddresses" TEXT NOT NULL,
    "Subject" TEXT NOT NULL,
    "BodyText" TEXT NOT NULL,
    "BodyHtml" TEXT NULL,
    "InReplyTo" TEXT NULL,
    "ReferencesJson" TEXT NOT NULL,
    "State" TEXT NOT NULL,
    "ErrorMessage" TEXT NULL,
    "UpdatedAt" TEXT NOT NULL
);
CREATE INDEX "IX_Attachments_AccountId_MessageId" ON "Attachments" ("AccountId", "MessageId");
CREATE INDEX "IX_DraftAttachments_AccountId_DraftId" ON "DraftAttachments" ("AccountId", "DraftId");
CREATE INDEX "IX_Drafts_AccountId" ON "Drafts" ("AccountId");
CREATE UNIQUE INDEX "IX_Mailboxes_AccountId_Path" ON "Mailboxes" ("AccountId", "Path");
CREATE UNIQUE INDEX "IX_Messages_AccountId_MailboxId_RemoteId" ON "Messages" ("AccountId", "MailboxId", "RemoteId");
CREATE INDEX "IX_OutboxAttachments_AccountId_OutboxItemId" ON "OutboxAttachments" ("AccountId", "OutboxItemId");
CREATE INDEX "IX_OutboxItems_AccountId" ON "OutboxItems" ("AccountId");
CREATE TABLE SchemaVersion (
    Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
    Version INTEGER NOT NULL
);
CREATE VIRTUAL TABLE MessageFts USING fts5(
    MessageId UNINDEXED,
    Subject,
    FromAddress,
    BodyText,
    HtmlText,
    tokenize = 'unicode61'
);
INSERT INTO "Accounts" VALUES('F88A9AE2-7A17-42B4-9281-56F22039DA62','Unit','me@example.org','imap.example.org',993,'smtp.example.org',587,'Password','account:f88a9ae2-7a17-42b4-9281-56f22039da62:credential',NULL,NULL,NULL);
INSERT INTO "Attachments" VALUES('2DD29D85-D01F-456E-88AC-C0A9A99F4F24','F88A9AE2-7A17-42B4-9281-56F22039DA62','8309C173-EF4F-4321-8961-CF34B0D4BDE4','test.txt','text/plain','accounts/f88a9ae2-7a17-42b4-9281-56f22039da62/blobs/2dd29d85-d01f-456e-88ac-c0a9a99f4f24',NULL);
INSERT INTO "DraftAttachments" VALUES('5FBD76FB-16D7-4783-9DCC-82039DEC1D36','F88A9AE2-7A17-42B4-9281-56F22039DA62','1E734245-BEE8-4737-9F8C-CC56809A8E46','test.txt','text/plain','accounts/f88a9ae2-7a17-42b4-9281-56f22039da62/blobs/5fbd76fb-16d7-4783-9dcc-82039dec1d36');
INSERT INTO "Drafts" VALUES('1E734245-BEE8-4737-9F8C-CC56809A8E46','F88A9AE2-7A17-42B4-9281-56F22039DA62','["them@example.org"]','[]','[]','draft','payload',NULL,NULL,'[]','2026-12-12 03:43:24.101423+00:00');
INSERT INTO "Mailboxes" VALUES('9317CFA1-7B58-46FE-A594-C177B29153FA','F88A9AE2-7A17-42B4-9281-56F22039DA62','INBOX','INBOX','Inbox',42);
INSERT INTO "MessageFts" VALUES('8309c173-ef4f-4321-8961-cf34b0d4bde4','Alpha','stub@example.org','testneedle','');
INSERT INTO "MessageFts" VALUES('e9e31383-c469-44e5-a4ee-7f12d41dcfc6','Beta','stub@example.org','','htmlneedle');
INSERT INTO "Messages" VALUES('8309C173-EF4F-4321-8961-CF34B0D4BDE4','F88A9AE2-7A17-42B4-9281-56F22039DA62','9317CFA1-7B58-46FE-A594-C177B29153FA','1','Alpha','stub@example.org','2026-12-12 03:43:22.9337025+00:00',0,0,'testneedle',NULL,'[]','[]',NULL,'[]');
INSERT INTO "Messages" VALUES('E9E31383-C469-44E5-A4EE-7F12D41DCFC6','F88A9AE2-7A17-42B4-9281-56F22039DA62','9317CFA1-7B58-46FE-A594-C177B29153FA','2','Beta','stub@example.org','2026-12-12 03:43:22.9339554+00:00',1,0,'','<b>htmlneedle</b>','[]','[]',NULL,'[]');
INSERT INTO "OutboxAttachments" VALUES('D5356286-43C2-45A2-BD96-4FDA54C5BA0E','F88A9AE2-7A17-42B4-9281-56F22039DA62','D4359AA9-A329-4A63-99C2-375094459D88','test.txt','text/plain','accounts/f88a9ae2-7a17-42b4-9281-56f22039da62/blobs/7f53ced1-ae6f-4f22-902b-eeadb46a386f');
INSERT INTO "OutboxItems" VALUES('D4359AA9-A329-4A63-99C2-375094459D88','F88A9AE2-7A17-42B4-9281-56F22039DA62','["them@example.org"]','[]','[]','queued','payload',NULL,NULL,'[]','Queued',NULL,'2026-12-12 03:43:24.17797+00:00');
INSERT INTO "SchemaVersion" VALUES(1,2);
INSERT INTO "Accounts" VALUES('F99A9AE2-7A17-42B4-9281-56F22039DA62','Other','other@example.org','imap.example.org',993,'smtp.example.org',587,'Password','account:f99a9ae2-7a17-42b4-9281-56f22039da62:credential',NULL,NULL,NULL);
