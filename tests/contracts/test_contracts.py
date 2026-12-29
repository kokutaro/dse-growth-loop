"""Offline contract checks; these do not exercise application authorization or AI."""
import copy
import json
from pathlib import Path
import unittest

from jsonschema import Draft202012Validator, FormatChecker
from openapi_spec_validator import validate
from contract_rules import validate_invariants, normalize_term

ROOT = Path(__file__).resolve().parents[2]
SPEC = ROOT / "docs/specs"


def read(name):
    return json.loads((SPEC / name).read_text())


class ContractsTests(unittest.TestCase):
    def test_departmentless_upload_keeps_optional_department_absent(self):
        document = json.loads((ROOT / 'tests/Dse.Tests/TestResults/report-unknown-contract.json').read_text())
        self.assertNotIn('departmentId', document)
        self.validator('Document').validate(document)

    def test_generated_worker_trial_metadata_is_read_only_contract_data(self):
        rows = json.loads((ROOT / 'tests/Dse.Tests/TestResults/worker-trial-contracts.json').read_text())
        self.assertTrue(any('workerTrial' in r['value'] for r in rows))
        self.assertTrue(any('workerTrialClaims' in r['value'] for r in rows))
        self.assertTrue(any(r['schema'] == 'Job' and 'workerTrialClaims' not in r['value'] for r in rows))
        for row in rows:
            with self.subTest(schema=row['schema'], state=row['value'].get('status')):
                self.validator(row['schema']).validate(row['value'])
        self.assertTrue(self.schema['$defs']['Document']['properties']['workerTrial']['readOnly'])
        self.assertTrue(self.schema['$defs']['Job']['properties']['workerTrialClaims']['readOnly'])
        document = copy.deepcopy(next(r['value'] for r in rows if r['schema'] == 'Document'))
        document['workerTrial']['expiresAt'] = 'invalid'
        self.assertFalse(self.validator('Document').is_valid(document))
        job = copy.deepcopy(next(r['value'] for r in rows if 'workerTrialClaims' in r['value']))
        job['workerTrialClaims']['arbitraryCheckpoint'] = {'trialId': 'trial-worker-x', 'claimedAt': '2026-11-09T00:00:00Z'}
        self.assertFalse(self.validator('Job').is_valid(job))

    def test_same_generation_retry_contract_fixture(self):
        rows = json.loads((ROOT / 'tests/Dse.Tests/TestResults/retry-contract.json').read_text())
        for row in rows:
            self.validator(row['schema']).validate(row['value'])

    @classmethod
    def setUpClass(cls):
        cls.schema = read("contracts.schema.json")
        cls.examples = read("examples.json")
        cls.taxonomy = read("taxonomy-v1.json")

    def validator(self, definition):
        return Draft202012Validator(
            {"$ref": f"#/$defs/{definition}", "$defs": self.schema["$defs"]},
            format_checker=FormatChecker(),
        )

    def test_generated_pipeline_deadline_diagnostics(self):
        for case in ('success', 'job_deadline', 'lease_renewal', 'ai_timeout', 'unknown'):
            path = ROOT / 'tests/Dse.Tests/TestResults' / f'pipeline-deadline-{case}.json'
            self.assertTrue(path.exists(), 'Run PipelineDeadlineReplayTests first')
            value = json.loads(path.read_text())
            self.validator('Job').validate(value['job'])
            self.validator('PipelineDiagnostics').validate(value['summary'])
            self.assertEqual(value['job']['id'], value['summary']['jobId'])
            self.assertEqual(value['job']['aggregateId'], value['summary']['aggregateId'])
            self.assertIsNone(value['summary']['sdkInternalRetryCount'])
            self.assertIsNotNone(value['summary']['processingStartedAt'])
            self.assertEqual((120, 60, 7), (value['jobSeconds'], value['aiSeconds'], value['maximumCalls']))
            if case == 'success':
                self.assertEqual(7, value['actualFixtureCalls'])
                self.assertTrue(any(s['readCacheHits'] for s in value['summary']['stages']))

    def test_generated_chat_assistance_contracts(self):
        path = ROOT / "tests/Dse.Tests/TestResults/chat-assistance-contract.json"
        self.assertTrue(path.exists(), "Run ChatAssistanceTests first")
        rows = json.loads(path.read_text())
        self.assertTrue(any(row["value"].get("messageKind") == "ai_case" for row in rows))
        for row in rows:
            self.validator(row["schema"]).validate(row["value"])

    def test_generated_profile_pipeline_contracts(self):
        path = ROOT / "tests/Dse.Tests/TestResults/profile-contract-fixture.json"
        if not path.exists():
            self.skipTest("Run ProfilePipelineTests first")
        for row in json.loads(path.read_text()):
            with self.subTest(schema=row["schema"], id=row["value"]["id"]):
                self.validator(row["schema"]).validate(row["value"])
                validate_invariants(row["schema"], row["value"], self.taxonomy)

    def test_fixed_template_contract_is_not_offered(self):
        self.assertNotIn('resumeImport', self.schema['$defs']['Document']['properties'])
        self.assertFalse(any(k.startswith('Resume') for k in self.schema['$defs']))
        api = read('openapi.json')
        self.assertFalse(any(k.startswith('Resume') for k in api['components']['schemas']))

    def test_generated_workbook_capture_contracts(self):
        path = ROOT / 'tests/Dse.Tests/TestResults/workbook-capture-contract.json'
        self.assertTrue(path.exists(), 'Run WorkbookTextFixtureTests first')
        rows = json.loads(path.read_text())
        self.assertTrue(any(r['schema'] == 'Document' and 'workbookCapture' in r['value'] for r in rows))
        for row in rows:
            with self.subTest(schema=row['schema'], id=row['value']['id']):
                self.validator(row['schema']).validate(row['value'])
                validate_invariants(row['schema'], row['value'], self.taxonomy)

    def test_workbook_auxiliary_text_and_replayed_run(self):
        examples = {row['name']: row['value'] for row in self.examples}
        span = examples['EvidenceSpan']
        self.validator('EvidenceSpan').validate(dict(span, location=dict(span['location'], type='sheetText')))
        run = examples['AiRun']
        trace = dict(run['trace'], cachedFromRunId='prior', cacheKind='durable',
                     durableResultVersion='pipeline-result-v1', attemptCount=0)
        self.validator('AiRun').validate(dict(run, operation='structureWorkbook', trace=trace))

    def test_workbook_batches_keep_individual_sections_and_synthetic_imports_bounded(self):
        examples = {row['name']: row['value'] for row in self.examples}
        refs = [dict(examples['Experience']['evidenceRefs'][0], id=f'cell-{i}') for i in range(353)]
        # A sheet boundary may end a batch well before the per-call evidence limit.
        batches = [refs[i:i + 16] for i in range(0, len(refs), 16)]
        sections = [
            dict(kind='project', evidenceIds=[r['id'] for r in batch],
                 startEvidenceId=None, endEvidenceId=None, precision='unknown', endState='unknown')
            for batch in batches
        ]
        self.assertGreater(len(sections), 20)
        version = 'workbook-batch-v3'
        doc = dict(examples['Document'], workbookStructureVersion=version,
                   workbookStructureRunIds=[f'run-{i}' for i in range(len(sections))],
                   workbookStructure={'sections': sections})
        validator = self.validator('Document')
        for saved_version in ('workbook-batch-v2', 'workbook-batch-v3'):
            with self.subTest(version=saved_version):
                value = dict(doc, workbookStructureVersion=saved_version)
                validator.validate(value)
                self.assertFalse(validator.is_valid(dict(value, workbookStructureRunId='old')))
                self.assertFalse(validator.is_valid(dict(value, syntheticTest=True)))
                del value['workbookStructureRunIds']
                self.assertFalse(validator.is_valid(value))
        for change in ({'workbookStructureRunIds': []}, {'workbookStructureRunIds': ['run-1', 'run-1']},
                       {'workbookStructure': {'sections': []}},
                       {'workbookStructure': {'sections': [dict(sections[0], evidenceIds=['a'] * 2)]}},
                       {'workbookStructure': {'sections': [dict(sections[0], evidenceIds=[r['id'] for r in refs[:101]])]}}):
            with self.subTest(fields=list(change)):
                self.assertFalse(validator.is_valid({**doc, **change}))
        single = dict(examples['Document'], syntheticTest=True, workbookStructureVersion='workbook-context-v3',
                      workbookStructureRunId='fixture', workbookStructure={'sections': [sections[0]]})
        validator.validate(single)
        self.assertFalse(validator.is_valid(dict(single, workbookStructure={'sections': sections[:3]})))
        experience = dict(examples['Experience'], workbookSectionKind='project',
                          workbookStructureVersion=version, evidenceRefs=refs[:100])
        self.validator('Experience').validate(experience)
        fragment = dict(experience, kind='departmentActivityFragment', skillQuotePolicy='specific-skills-cell-v1',
                        periodState='source_precision_resolved', workbookPeriodVersion='workbook-period-v2')
        del fragment['personId'], fragment['etag']
        fragments = [dict(fragment, id=f'fragment-{i}', evidenceRefs=batch) for i, batch in enumerate(batches)]
        department = dict(examples['DepartmentActivity'], evidenceRefs=refs, fragments=fragments)
        self.validator('DepartmentActivity').validate(department)
        del department['etag']
        self.assertFalse(self.validator('DepartmentActivity').is_valid(department))
        for name, row in [('Experience', experience), ('DepartmentActivityFragment', fragment)]:
            self.validator(name).validate(dict(row, workbookStructureVersion='workbook-batch-v2'))
            self.assertFalse(self.validator(name).is_valid(dict(row, evidenceRefs=refs[:101])))

    def test_workbook_aggregate_counts_and_profile_edits_are_independent_of_batch_size(self):
        defs = self.schema['$defs']
        for name, fields in [('Person', ('experienceIds', 'evidenceRefs', 'projectionIds')),
                             ('DepartmentActivity', ('fragments', 'evidenceRefs', 'projectionIds')),
                             ('Document', ('workbookStructureRunIds',)),
                             ('ProfileUpdate', ('experienceEdits',))]:
            for field in fields:
                self.assertNotIn('maxItems', defs[name]['properties'][field])
        sections = defs['Document']['properties']['workbookStructure']['properties']['sections']
        self.assertNotIn('maxItems', sections)
        self.assertEqual(100, sections['items']['properties']['evidenceIds']['maxItems'])
        examples = {row['name']: row['value'] for row in self.examples}
        person = dict(examples['Person'], experienceIds=[f'exp-{i}' for i in range(101)],
                      projectionIds=[f'unit-{i}' for i in range(101)])
        self.validator('Person').validate(person)
        edits = [dict(experienceId=key, description='架空案件の試験', period=examples['Experience']['period'])
                 for key in person['experienceIds']]
        update = dict(displayName='架空の担当者', available=True, action='confirm', experienceEdits=edits)
        self.validator('ProfileUpdate').validate(update)
        self.assertFalse(self.validator('ProfileUpdate').is_valid(dict(update, experienceEdits=edits + edits[:1])))

    def test_pipeline_workbook_progress_exposes_saved_counts_without_blob_keys(self):
        api = read('openapi.json')
        response = api['paths']['/api/v1/documents/{documentId}/pipeline']['get']['responses']['200']
        validator = Draft202012Validator({**response['content']['application/json']['schema'],
                                          'components': api['components']})
        capture = dict(version='workbook-cells-v1', sheets=['架空業務'], cellCount=2200, spanCount=2101,
                       maxEvidence=100, structuredEvidenceCount=2101, processedEvidenceCount=2101,
                       batchCount=22, warnings=[])
        result = dict(runs=[], moreRuns=False, extractionState='complete', aiState='complete',
                      workbookCapture=capture, processingMode='fixture', sourceVersion=1,
                      generation=None, resultId='person-01', job=None)
        validator.validate(result)
        pending = dict(result, aiState='queued', processingMode='', resultId='')
        self.assertFalse(validator.is_valid(pending))
        progress = dict(capture, structuredEvidenceCount=1750, processedEvidenceCount=0, batchCount=0)
        validator.validate(dict(pending, workbookCapture=progress))
        validator.validate(dict(pending, workbookCapture=None, runs=None))
        for changes in ({'maxEvidence': 353}, {'cellCount': 50001}, {'structuredEvidenceCount': -1},
                        {'processedEvidenceCount': -1}, {'batchCount': -1},
                        {'manifestBlobKey': 'private-path'}):
            self.assertFalse(validator.is_valid(dict(result, workbookCapture={**capture, **changes})))

    def test_reextraction_generation_contracts(self):
        path = ROOT / 'tests/Dse.Tests/TestResults/reextraction-contract.json'
        self.assertTrue(path.exists(), 'Run ReextractionGenerationTests first')
        rows = json.loads(path.read_text())
        for row in rows:
            with self.subTest(schema=row['schema'], id=row['value']['id']):
                self.validator(row['schema']).validate(row['value'])
        quote = next(row['value']['generationEstimate'] for row in rows if 'generationEstimate' in row['value'])
        self.assertEqual((7, 1, 3, 3), tuple(quote[field] for field in
                         ('maxCalls', 'structureMax', 'skillExtractionMax', 'classificationMax')))
        estimate = self.validator('ReextractionEstimate')
        estimate.validate({**quote, 'availability': 'new'})
        self.assertFalse(estimate.is_valid({**quote, 'structureMax': 4}))
        self.assertFalse(estimate.is_valid({**quote, 'classificationMax': 4}))
        self.assertFalse(estimate.is_valid({**quote, 'skillExtractionMax': 4}))
        api = read('openapi-synthetic-tests-v1.json')
        validate(api)
        start = api['paths']['/api/v1/admin/test-people/{id}/documents/{documentId}/reextractions']['post']
        self.assertTrue(start['security'])
        self.assertEqual(['member', 'operator'], start['x-required-roles'])
        self.assertTrue(start['x-current-owner-and-scope-required'])

    def test_knowledge_runtime_openapi(self):
        api = read("openapi-knowledge-v1.json")
        validate(api)
        self.assertEqual(10, len(api["paths"]))
        for path, methods in api["paths"].items():
            for method, operation in methods.items():
                self.assertTrue(operation["security"])
                if method == "post" and not path.endswith("knowledge-recovery"):
                    refs = [p.get("$ref") for p in operation["parameters"]]
                    self.assertIn("#/components/parameters/IdempotencyKey", refs)
                    self.assertIn("#/components/parameters/IfMatch", refs)

    def test_business_analysis_runtime_openapi(self):
        api = read("openapi-business-analysis-v1.json")
        validate(api)
        self.assertEqual(5, len(api["paths"]))
        for path, methods in api["paths"].items():
            for method, operation in methods.items():
                self.assertTrue(operation["security"])
                capability = path.endswith("capabilities")
                self.assertEqual([] if capability else ["member", "analyst"], operation["x-required-roles"])
                self.assertEqual(not capability, operation["x-requires-owner"])
                self.assertEqual(not capability, operation["x-revalidates-current-analysis-consent"])
                headers = operation["responses"]["200"]["headers"]
                self.assertEqual("no-store", headers["Cache-Control"]["schema"]["const"])
                self.assertEqual("ETag" in headers, not path.endswith(("{knowledgeId}", "capabilities")))
                if method in ("post", "patch"):
                    refs = [p.get("$ref") for p in operation["parameters"]]
                    self.assertIn("#/components/parameters/IdempotencyKey", refs)
                    self.assertEqual("#/components/parameters/IfMatch" in refs, method == "patch")
        start = api["paths"]["/api/v1/business-analysis"]["post"]
        self.assertIn("ANALYSIS_RECOVERY_REQUIRED", start["responses"]["409"]["description"])
        self.assertIn("ANALYSIS_LIVE_NOT_ENABLED", start["responses"]["501"]["description"])
        self.assertIn("AI_BUDGET_STOPPED", start["responses"]["409"]["description"])
        self.assertIn("ANALYSIS_LIVE_CONFIGURATION_INVALID", start["responses"]["422"]["description"])
        self.assertFalse(api["x-offline-recovery"]["httpEndpoint"])
        self.assertEqual(0, api["x-offline-recovery"]["refundJpy"])
        self.assertFalse(api["x-production-restrictions"]["automaticRetry"])
        schemas = api["components"]["schemas"]
        request = Draft202012Validator(schemas["StartRequest"], format_checker=FormatChecker())
        request.validate({"runId": "analysis-run-20261011", "cutoff": "2026-10-11T00:00:00Z", "configVersion": "business-analysis-demo-v1"})
        self.assertFalse(request.is_valid({"runId": "bad/id", "cutoff": "tomorrow", "configVersion": "live-v1"}))
        decision = Draft202012Validator(schemas["DecisionRequest"])
        decision.validate({"status": "investigating", "groupId": None})
        self.assertFalse(decision.is_valid({"status": "market_validated"}))
        capabilities = Draft202012Validator(schemas["Capabilities"])
        forbidden = {"allowed": False, "enabled": False, "configVersion": "business-analysis-live-v1", "mode": "live", "reason": "FORBIDDEN", "automaticRetry": False, "requestOwnerKey": None, "currentTime": None}
        capabilities.validate(forbidden)
        allowed = {**forbidden, "allowed": True, "enabled": True, "reason": None, "requestOwnerKey": "abr-" + "a" * 64, "currentTime": "2026-10-11T00:00:00Z"}
        capabilities.validate(allowed)
        self.assertFalse(capabilities.is_valid({**allowed, "requestOwnerKey": "principal-person-01"}))
        self.assertFalse(capabilities.is_valid({**forbidden, "requestOwnerKey": allowed["requestOwnerKey"]}))
        self.assertFalse(capabilities.is_valid({**forbidden, "enabled": True}))

    def test_workspace_contract_opaque_dtos_and_independent_name_consent(self):
        api = read("openapi-workspace-v1.json")
        validate(api)
        boundary = api["x-privacy-boundary"]
        self.assertTrue(boundary["structuredIdentifiersRemoved"])
        self.assertFalse(boundary["freeTextAnonymized"])
        self.assertTrue(boundary["casePublicationConsentIndependent"])
        self.assertTrue(boundary["identityDisclosureRequiresAllCurrentConsents"])
        for methods in api["paths"].values():
            for operation in methods.values():
                self.assertTrue(operation["security"])
                success = operation["responses"].get("200", operation["responses"].get("201"))
                self.assertEqual("no-store", success["headers"]["Cache-Control"]["schema"]["const"])
        components = api["components"]
        def check(name, value):
            return Draft202012Validator({"$ref": "#/components/schemas/" + name, "components": components}, format_checker=FormatChecker()).is_valid(value)
        room = "awr-" + "1" * 32
        alias = "awa-" + "2" * 32
        self.assertTrue(check("RoomId", room))
        self.assertFalse(check("RoomId", "demo-session-01"))
        participant = {"aliasId": alias, "aliasLabel": "協力者1", "sharedName": None}
        view = {"roomId": room, "reviewedVersion": "a" * 64, "fieldSet": "profile-display-name-v1", "etag": '"current"', "selfConsent": True, "state": "pending", "participants": [participant]}
        self.assertTrue(check("IdentityView", view))
        leaked = copy.deepcopy(view)
        leaked["participants"][0]["sharedName"] = "本人表示名"
        self.assertFalse(check("IdentityView", leaked), "Names cannot be disclosed in a pending consent view")
        for private_field in ("personId", "principalId", "ownerId", "tenantId", "sessionId", "sourceId"):
            self.assertFalse(check("IdentityView", {**view, private_field: "internal-id"}))
        consent = {"granted": True, "reviewedVersion": "a" * 64, "fieldSet": "profile-display-name-v1"}
        self.assertTrue(check("IdentityConsentRequest", consent))
        self.assertFalse(check("IdentityConsentRequest", {**consent, "personId": "someone-else"}))
        self.assertFalse(check("IdentityConsentRequest", {**consent, "publication": True}))
        candidate = {"token": "awt-" + "3" * 32, "aliasLabel": "協力候補1", "matchingRoutes": ["terms"]}
        self.assertTrue(check("Candidate", candidate))
        self.assertFalse(check("Candidate", {**candidate, "token": "person-01"}))
        self.assertFalse(check("Candidate", {**candidate, "personId": "person-01"}))
        metadata = {"departmentId": "awd-" + "4" * 32, "resolution": None, "reportedHours": None, "recurrences": None, "feedback": None}
        self.assertTrue(check("AnalysisMetadata", metadata))
        self.assertFalse(check("AnalysisMetadata", {**metadata, "departmentId": "internal-department"}))

    def test_workspace_candidate_search_is_explicit_and_only_returns_anonymous_evidence(self):
        document = read("openapi-workspace-v1.json")
        resource = document["paths"]["/api/v1/workspace/challenges/{id}/candidate-search"]
        self.assertEqual({"post"}, set(resource))
        operation = resource["post"]
        self.assertEqual(["member"], operation["x-required-roles"])
        self.assertTrue(operation["x-current-source-authorization"])

        def validator(body):
            schema = body["content"]["application/json"]["schema"]
            return Draft202012Validator({**schema, "components": document["components"]})

        request = validator(operation["requestBody"])
        request.validate({"useOpenAi": True})
        for invalid in ({}, {"useOpenAi": False}, {"useOpenAi": True, "personId": "internal"}):
            self.assertFalse(request.is_valid(invalid))

        response = validator(operation["responses"]["200"])
        match = {"relevance": "direct", "role": "contributor", "periodBand": "sixToTwelveMonths",
                 "topic": "ラダー", "activity": "design"}
        first = {"token": "awt-" + "1" * 32, "aliasLabel": "協力候補1",
                 "matchingRoutes": ["semanticPractice"], "match": match}
        listed = {"relevance": "listed", "role": "unknown", "periodBand": "oneToTwoYears", "topic": "Blazor"}
        second = {"token": "awt-" + "2" * 32, "aliasLabel": "協力候補2",
                  "matchingRoutes": ["technologyList"], "match": listed}
        inferred = dict(listed, relevance="inferred", role="contributor", activity="implementation",
                        confidence="high", support=["projectWork", "acquiredSkill", "multipleProjects"])
        third = dict(first, token="awt-" + "3" * 32, aliasLabel="協力候補3",
                     matchingRoutes=["inferredPractice"], match=inferred)
        for mode in ("openai", "mixed", "cached"):
            response.validate({"mode": mode, "items": [first, second, third]})
        response.validate({"mode": "openai", "items": [
            dict(third, match=dict(inferred, confidence="moderate", support=["projectWork"]))]})
        for extra in (dict(confidence="certain"), dict(confidence="moderate"), dict(role="unknown"),
                      dict(support=["projectWork"]), dict(support=["acquiredSkill", "multipleProjects"]),
                      dict(support=["projectWork", "projectWork"]), dict(support=["projectWork", "raw"])):
            bad = dict(third, match=dict(inferred, **extra))
            self.assertFalse(response.is_valid({"mode": "openai", "items": [bad]}))
        response.validate({"mode": "noSources", "items": []})
        self.assertFalse(response.is_valid({"mode": "noSources", "items": [first]}))
        self.assertFalse(response.is_valid({"mode": "openai", "items": [first] * 11}))
        for invalid in (dict(first, personId="internal"), dict(first, score=86), dict(first, token="internal"),
                        dict(first, match=dict(match, quote="source text")), dict(first, match=listed),
                        dict(first, match=inferred), dict(third, match=match), dict(third, match=listed),
                        dict(second, match=dict(listed, confidence="high")),
                        dict(second, match=dict(listed, role="lead")), dict(second, match=dict(listed, activity="design"))):
            self.assertFalse(response.is_valid({"mode": "openai", "items": [invalid]}))

    def test_anonymous_matching_run_records_model_and_ranking_without_a_person_score(self):
        run = next(row["value"] for row in self.examples if row["name"] == "AiRun")
        trace = dict(run["trace"], promptVersion="invitation-match-v1", projectCount=7,
                     rankingVersion="invitation-ranking-v1", responseModel="gpt-6-luna")
        validator = self.validator("AiRun")
        record = dict(run, operation="matchInvitation", trace=trace)
        validator.validate(record)
        validator.validate(dict(record, trace=dict(trace, promptVersion="invitation-match-v2",
                                                  rankingVersion="invitation-ranking-v2")))
        cached = {key: value for key, value in trace.items() if key != "responseModel"}
        validator.validate(dict(record, trace=dict(cached, attemptCount=0, cachedFromRunId="prior")))
        for invalid in (dict(trace, projectCount=0), dict(trace, score=86), run["trace"]):
            self.assertFalse(validator.is_valid(dict(record, trace=invalid)))

    def test_operation_export_contract_keeps_partial_unknown_and_private_fields_out(self):
        api = read("openapi-workspace-v1.json")
        operation = api["paths"]["/api/v1/operation-measurements"]["get"]
        self.assertEqual(["operator"], operation["x-required-roles"])
        validator = Draft202012Validator({"$ref": "#/components/schemas/MeasurementExport", "components": api["components"]}, format_checker=FormatChecker())
        report = {"schemaVersion": "issue34-operation-export-v1", "runId": "a" * 32, "evidenceKind": "fixture", "state": "incomplete", "observedAt": "2026-10-11T00:00:00Z", "operations": [], "observedSdkRequestUnits": None, "completeRequestUnits": None, "completeMeasurement": False, "acceptanceGatePassed": False, "droppedOperations": 0, "missingExpectedKinds": [], "unknownComponents": ["invoice_reconciliation"], "limitations": ["Partial observations only"]}
        validator.validate(report)
        for patch in ({"completeMeasurement": True}, {"acceptanceGatePassed": True}, {"completeRequestUnits": 0}, {"unknownComponents": []}, {"tenantId": "internal"}, {"requestBody": "private"}):
            with self.subTest(patch=patch):
                self.assertFalse(validator.is_valid({**report, **patch}))

    def test_generated_knowledge_contracts(self):
        path = ROOT / "tests/Dse.Tests/TestResults/knowledge-contract-fixture.json"
        if not path.exists():
            self.skipTest("Run KnowledgeTests first")
        for row in json.loads(path.read_text()):
            with self.subTest(schema=row["schema"], id=row["value"]["id"]):
                self.validator(row["schema"]).validate(row["value"])
                validate_invariants(row["schema"], row["value"], self.taxonomy)

    def test_product_choice_trace_and_saved_proposal_contracts(self):
        rows = json.loads((ROOT / "tests/Dse.Tests/TestResults/skill-choice-contracts.json").read_text())
        self.assertEqual({"RunTrace", "SkillMatchProposal"}, {row["schema"] for row in rows})
        for row in rows:
            self.validator(row["schema"]).validate(row["value"])

    def test_schema_and_every_named_example(self):
        Draft202012Validator.check_schema(self.schema)
        covered = set()
        for case in self.examples:
            with self.subTest(case=case["name"]):
                self.validator(case["schema"]).validate(case["value"])
                validate_invariants(case["schema"], case["value"], self.taxonomy)
                covered.add(case["schema"])
        required = set(self.schema["x-example-required"])
        self.assertFalse(required - covered, required - covered)

    def test_invalid_inputs_rejected_at_expected_field(self):
        cases = read("invalid-examples.json")
        self.assertGreaterEqual(len(cases), 20)
        for case in cases:
            with self.subTest(case=case["name"]):
                errors = list(self.validator(case["schema"]).iter_errors(case["value"]))
                self.assertTrue(errors, "invalid example was accepted")
                self.assertTrue(any(case["field"] in list(e.absolute_path) for e in errors)
                                or case["field"] == "$", errors)

    def test_openapi_and_local_references(self):
        api = read("openapi.json")
        validate(api)
        def walk(value):
            if isinstance(value, dict):
                if "$ref" in value:
                    self.assertTrue(value["$ref"].startswith("#/"))
                    target = api
                    for token in value["$ref"][2:].split("/"):
                        target = target[token.replace("~1", "/").replace("~0", "~")]
                for child in value.values():
                    walk(child)
            elif isinstance(value, list):
                for child in value:
                    walk(child)
        walk(api)
        for name, schema in self.schema["$defs"].items():
            expected = json.loads(json.dumps(schema).replace("#/$defs/", "#/components/schemas/"))
            self.assertEqual(api["components"]["schemas"][name], expected)

        for path, methods in api["paths"].items():
            for method, operation in methods.items():
                with self.subTest(path=path, method=method):
                    self.assertTrue(operation["security"])
                    for status in ("400", "401", "403", "404", "409", "412", "413", "429"):
                        self.assertIn(status, operation["responses"])
                    if method in ("post", "patch", "put"):
                        refs = [p.get("$ref") for p in operation["parameters"]]
                        self.assertIn("#/components/parameters/IdempotencyKey", refs)
                        if operation["x-requires-current-version"]:
                            self.assertIn("#/components/parameters/IfMatch", refs)

    def test_natural_search_v2_contract_and_generated_audit(self):
        api = read("openapi-search-v2.json")
        validate(api)
        path = ROOT / "tests/Dse.Tests/TestResults/natural-search-contract.json"
        if not path.exists():
            self.skipTest("Run NaturalSearchTests first")
        self.validator("RetrievalRun").validate(json.loads(path.read_text()))
        response = json.loads(path.with_name("natural-search-response.json").read_text())
        Draft202012Validator({"$ref": "#/components/schemas/Response", "components": api["components"]}).validate(response)

    def test_transition_contract_rejects_forbidden_actors_and_edges(self):
        transitions = read("transitions.json")
        for case in read("transition-examples.json"):
            with self.subTest(case=case):
                permitted = any(
                    row["from"] == case["from"] and row["to"] == case["to"]
                    and case["actor"] in row["actors"]
                    and set(row["guards"]).issubset(case["guards"])
                    for row in transitions[case["machine"]]
                )
                self.assertEqual(permitted, case["allowed"])

    def test_choice_keeps_complete_distribution_and_separate_confidence(self):
        categories = self.taxonomy["axes"][0]["categoryIds"]
        for case in self.examples:
            if case["schema"] != "ClassificationResult":
                continue
            value = case["value"]
            self.assertEqual(set(value["probabilities"]), set(categories))
            self.assertAlmostEqual(sum(value["probabilities"].values()), 1, places=6)
            self.assertIn(value["choice"], categories)
            self.assertIn("confidence", value)
        choice = next(c["value"] for c in self.examples if c["schema"] == "ClassificationResult")
        for category in categories:
            broken = copy.deepcopy(choice)
            del broken["probabilities"][category]
            self.assertFalse(self.validator("ClassificationResult").is_valid(broken))

    def test_actual_ai_run_trace_matches_contract(self):
        value = json.loads((ROOT / "tests/Dse.Tests/TestResults/ai-run.json").read_text())
        self.validator("AiRun").validate(value)
        validate_invariants("AiRun", value, self.taxonomy)
        self.assertEqual(value["trace"]["attemptCount"], 1)
        self.assertFalse(value["trace"]["usageEstimated"])

    def test_actual_disabled_accounting_trace_matches_contract_without_cost_claims(self):
        value = json.loads((ROOT / "tests/Dse.Tests/TestResults/ai-run-disabled.json").read_text())
        self.validator("AiRun").validate(value)
        validate_invariants("AiRun", value, self.taxonomy)
        self.assertEqual(value["trace"]["accountingMode"], "Disabled")
        self.assertIsNone(value["trace"]["estimatedCostJpy"])
        for mode, cost in [("Disabled", 0), ("Ledger", None), ("unknown", None)]:
            broken = copy.deepcopy(value)
            broken["trace"].update(accountingMode=mode, estimatedCostJpy=cost)
            self.assertFalse(self.validator("AiRun").is_valid(broken))

    def test_business_analysis_traces_match_both_accounting_modes(self):
        for mode in ("disabled", "ledger"):
            value = json.loads((ROOT / f"tests/Dse.Tests/TestResults/business-ai-run-{mode}.json").read_text())
            self.validator("RunTrace").validate(value["trace"])
            self.assertEqual(value["trace"]["accountingMode"], mode.title())
            if mode == "disabled":
                self.assertIsNone(value["trace"]["estimatedCostJpy"])

    def test_fixture_compatibility_uses_actual_domain_serialization(self):
        # Exported by FixtureContractTests; no second hand-copied fixture.
        fixture_path = ROOT / "tests/Dse.Tests/TestResults/contract-fixture.json"
        self.assertTrue(fixture_path.exists(), "Run dotnet test tests/Dse.Tests first")
        fixtures = json.loads(fixture_path.read_text())
        self.assertEqual(len(fixtures), 4)
        categories = set(self.taxonomy["axes"][0]["categoryIds"])
        for fixture in fixtures:
            self.validator("LegacySearchUnit").validate(fixture)
            self.assertEqual(fixture["taxonomyVersion"], self.taxonomy["version"])
            self.assertTrue({c["categoryId"] for c in fixture["classifications"]} <= categories)
            self.assertTrue({s["signalId"] for s in fixture["experienceSignals"]}
                            <= set(self.taxonomy["signalIds"]))

    def test_real_ingestion_records_match_contract(self):
        path = ROOT / 'tests/Dse.Tests/TestResults/ingestion-contract-fixture.json'
        self.assertTrue(path.exists(), 'Run dotnet test first')
        for row in json.loads(path.read_text()):
            with self.subTest(schema=row['schema']):
                self.validator(row['schema']).validate(row['value'])

    def test_real_conversation_records_match_contract(self):
        path = ROOT / 'tests/Dse.Tests/TestResults/conversation-contract-fixture.json'
        self.assertTrue(path.exists(), 'Run dotnet test first')
        for row in json.loads(path.read_text()):
            with self.subTest(schema=row['schema']):
                self.validator(row['schema']).validate(row['value'])

    def test_cross_field_invalid_examples(self):
        examples = {c["name"]: c for c in self.examples}
        mutations = [
            ("Document", {"activeVersion": 2}),
            ("Experience", {"period": {"start": "2026-09-23", "end": "2026-01-01", "precision": "day", "months": 8}}),
            ("Experience", {"period": {"start": None, "end": None, "precision": "unknown", "months": 0}}),
            ("ClassificationResult", {"probabilities": dict.fromkeys(self.taxonomy["axes"][0]["categoryIds"], 0.5)}),
            ("ClassificationResult", {"choice": "software"}),
            ("ClassificationResult", {"origin": "ai", "confidence": None}),
            ("ClassificationResult", {"aiRunId": "invented-run"}),
            ("Experience", {"correctedBy": None}),
            ("ExperienceSignal", {"evidenceRefs": []}),
            ("SearchUnit", {"classifications": [{"axis": "domain", "categoryId": "sales", "probability": 1}]}),
            ("SearchUnit", {"classifications": [{"axis": "domain", "categoryId": "sales", "probability": 0.7}, {"axis": "domain", "categoryId": "sales", "probability": 0.3}]}),
            ("AiRun", {"container": "conversations", "sessionId": None}),
            ("ai-stopped", {"errorCode": "AI_FAILED"}),
            ("ai-stopped", {"trace": {**examples["ai-stopped"]["value"]["trace"], "inputTokens": 10}}),
            ("Session", {"sessionId": "other-session"}),
            ("Message", {"authorType": "ai"}),
            ("Challenge", {"analysisConsent": "granted", "consentedVersion": None}),
            ("Challenge", {"analysisConsent": "granted", "consentedVersion": 2}),
            ("published-knowledge", {"approvedBy": None}),
            ("analysis-consented-knowledge", {"analysisConfirmations": []}),
            ("analysis-consented-knowledge", {"status": "withdrawn", "activeVersion": None}),
            ("published-knowledge", {"confirmations": []}),
            ("published-knowledge", {"confirmations": [{"personId": "demo-person-01", "version": 2, "scopeIds": ["demo"], "confirmedAt": "2026-09-23T00:00:00Z"}]}),
            ("withdrawn-knowledge", {"activeVersion": 1}),
            ("SearchResponse", {"code": "AI_FAILED"}),
            ("SearchResponse", {"candidates": [examples["SearchUnit"]["value"]]}),
        ]
        for name, patch in mutations:
            with self.subTest(name=name, patch=patch):
                case = examples[name]
                value = {**copy.deepcopy(case["value"]), **patch}
                self.validator(case["schema"]).validate(value)
                with self.assertRaises(ValueError):
                    validate_invariants(case["schema"], value, self.taxonomy)

    def test_normalization_dictionary_examples(self):
        dictionary = read("normalization-v1.json")
        for case in dictionary["examples"]:
            self.assertEqual(normalize_term(case["input"], dictionary), case["output"])

    def test_distinct_failure_and_unsaved_examples(self):
        examples = {c["name"]: c["value"] for c in self.examples}
        self.assertEqual(examples["correction-conflict"]["code"], "CORRECTION_CONFLICT")
        self.assertEqual(examples["withdrawn-knowledge"]["status"], "withdrawn")
        self.assertEqual(examples["notification-missed"]["notificationState"], "pending")
        self.assertEqual(examples["ai-stopped"]["status"], "budget_stopped")
        unsaved = examples["unsaved-message"]
        self.assertNotIn("id", unsaved)
        self.assertNotIn("sequence", unsaved)
        self.assertFalse(self.validator("Message").is_valid(unsaved))


if __name__ == "__main__":
    unittest.main()
