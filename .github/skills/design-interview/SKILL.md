---
name: design-interview
description: Interview a developer to uncover design intent, invariants, compatibility constraints, and failure modes that code analysis alone cannot establish, then capture confirmed knowledge in nearby Markdown or API comments. Use when explicitly asked to interview an expert or develop documentation through a design conversation; accepts a file, subsystem, or focused topic.
disable-model-invocation: true
---

# Design interview

Produce documentation that saves the next coding agent an investigation and
prevents plausible but incorrect changes. Interview for missing knowledge, not
for a narration of the source. Keep the method repository-independent; derive
domain rules from this repository's instructions and evidence.

## Invocation and scope

Interview request: $ARGUMENTS

Examples:

```text
/design-interview src\libraries\Microsoft.PowerFx.Core\Public\Values\FormulaValue.cs
/design-interview FormulaValue.cs; focus on ownership, mutation, and aliasing
/design-interview Binding; focus on overload selection; spend about 15 minutes
/design-interview continue FormulaValue.cs; summarize confirmed points before the next question
```

These are free-form requests, not a required argument grammar. Honor supplied
files, topics, exclusions, time/question budgets, and documentation destinations.
Do not silently expand a focused interview into a subsystem-wide questionnaire.
Resolve an unambiguous filename yourself. Ask for scope only when it is missing
or genuinely ambiguous. Use known conversation context before asking the expert
to repeat prior answers. On resumption, summarize what is known, confirmed, and
still open rather than restarting the interview.

## 1. Prepare before consuming expert time

- Read applicable repository instructions, the target source, and nearby docs.
- Follow a bounded set of relevant producers, consumers, and existing tests to
  establish the current behavior. Trace one representative example when useful.
  Do not map the entire repository before the first question.
- For polymorphic APIs, inspect representative concrete overrides and relevant
  options, not just the base declaration. Their contracts or tradeoffs can differ.
- For a non-obvious inherited contract, use targeted history/blame to identify
  its introducing change and inspect accessible PR rationale before asking the
  expert. Follow later contract-changing edits when relevant, without surveying
  the entire history. If rationale is unavailable, state that limitation. Cite
  an existing explanation rather than asking the expert to rediscover it.
- Follow relevant linked design issues when a PR delegates its explanation to
  them. Respect access boundaries. Distinguish a historical requirement from
  evidence that it is implemented in the current code, especially across hosts.
- Distinguish source-observed behavior, test-established behavior, documented
  intent, and hypotheses. An implementation is evidence of what happens, not
  proof of why it is correct. A passing test is not a universal contract.
- When a public type fronts a richer internal one (for example `FormulaType` over
  `DType`), the split may be a deliberate compatibility boundary from the
  product's extraction history, not duplication. Look for the public/internal
  pair, and ask the expert about origin and still-required internal consumers
  early, since neither is recoverable from this repository.
- Before making broad claims such as losslessness or exact equivalence, inspect
  relevant test tolerances and normalization. A round-trip test that truncates
  precision before comparison does not establish full-fidelity preservation.
  Verify a distinguishing boundary case when useful, and keep an observed
  implementation limitation separate from the intended contract.
- Use focused tests or temporary diagnostics only when they answer a specific
  uncertainty. Do not claim debugger/test evidence you did not obtain, leave
  instrumentation behind, or change semantics/expected results to test a guess.
- When the host supports sub-agents, delegate independent fact-finding (blame and
  PR archaeology, comparison of sibling consumers, locating tests for a claim) to
  parallel read-only explore agents with a bounded question each, and ask for
  evidence, not advice. Verify each load-bearing claim a sub-agent reports against
  the source before using it (one reported a visitor as handling a node that the
  source shows throwing). Keep the expert conversation and the final judgment in
  the main session, and do not delegate a single continuous trace.

Prepare a small candidate question bank, not a fixed questionnaire. For each
candidate, identify the observation, missing knowledge, likely coding mistake,
and what the answer would add to documentation. Keep working notes in the
conversation or permitted session storage, not unsolicited repository files.

Keep the candidates as a small design tree, not a flat list. Track each question
as open, settled, or dropped (answered by code or history), and note which settled
answer it depends on. The frontier is every open question whose prerequisites are
already settled. Recompute it after each answer, and show the expert a short tree
or status summary when resuming. A session store table is a good home for this.

## 2. Choose questions by expected value

Prioritize expected mistakes prevented and breadth of downstream impact,
weighted by uncertainty that an expert can resolve and the effort to answer.
Dependencies matter: ask a foundational question before questions whose premise
depends on its answer. Re-rank after each substantive answer.

High-value subjects include:

- Invariants that connect multiple components or backends.
- Ownership, lifetime, mutation, identity, and concurrency boundaries.
- Compatibility commitments versus incidental implementation behavior.
- Error/recovery guarantees and unsupported states.
- Metadata whose purpose becomes apparent only at distant consumers.
- Rejected alternatives and historical reasons a tempting simplification fails.
- Real host scenarios and counterexamples not represented in existing tests.

Avoid method inventories, facts directly available in code, repeated questions,
speculative future-feature brainstorming, and questions disconnected from the
requested scope. More candidate questions can improve coverage; exhausting the
bank is not a success criterion.

## 3. Conduct an adaptive conversation

Introduce the scope and two or three likely knowledge gaps briefly. This is an
agenda, not a demand that the expert answer every topic. Then ask one substantive
question at a time. If the expert prefers asynchronous responses or a batch,
provide a small prioritized group and make its dependencies explicit; do not
assume an answer to an earlier question in a later one.

When two or three frontier questions are independent, you may offer them as one
numbered round instead of separate turns. Keep a round to at most three questions,
never put a question in a round whose premise depends on another question in that
round, and let the expert answer only some of them. Use single questions for
anything that needs a long explanation or a follow-up.

Give a recommended answer only for decisions the expert is entitled to simply
accept, such as where to record a rule or how to word it, and word it so that
"yes" accepts it. For questions about intent, rationale, or history, stay
neutral: a recommendation anchors the expert and has previously produced a
framing they had to correct.

Use the host's structured question tool when available. Put essential source
context in the question because tool output may not be visible to the expert.
The question must stand alone: never refer to "the answer above" or to text in
earlier chat, because the expert may not see it (a round that did this had to be
re-asked in full).
Default to free-text answers; do not constrain an expert's explanation to guessed
multiple-choice options. A question should contain:

1. A concise, accurately sourced observation, with file/member names.
2. One genuine uncertainty about intent, rationale, or a required boundary.
3. The practical reason the answer matters, when it is not already obvious.

Ask neutrally. Do not present a suspected bug as established, embed an unverified
explanation in the question, or seek agreement with a preferred implementation.
Say when a premise is only a hypothesis. Questions should be easy to correct.
For abstract contract questions, supply a minimal caller scenario and explain
which documentation or maintenance decision depends on the answer. Distinguish
a hypothetical risk from an observed failure. If asked to explain the problem,
clarify the scenario before seeking a policy decision; the original question may
have assumed an unsupported use case.

Use each answer to guide both research and follow-up questions.

Insight beyond the code often comes from challenge, not just questions. When
the expert's answer or a design decision is significant, propose one plausible
alternative design for the same problem and ask why it was not chosen, for
example a different layering, representation, ownership model, or public/internal
split. Ask it neutrally, as a genuine "why not X?", only when the answer would
reveal a constraint, rejected tradeoff, or history that prevents a wrong change.
Do not offer alternatives as an attack, as speculative future-feature
brainstorming, or after the answer is already evident from history or code. Limit
it to one alternative at a time; record the rationale, not the alternative itself,
unless the expert wants the rejected option documented as a warning.

Do not infer intent from visibility or structure alone. In the IR trial,
`internal` looked deliberate; the real intent was "intended to be public, not yet
done". Ask whether a boundary is a permanent design or a current stage, and record
the difference.

Before asking a follow-up, consider whether the answer supplies a new research
lead: a concrete subtype, host scenario, limitation, term, owner, or PR. When a
bounded source/history investigation could settle the next question, do that
work first. Preparation is continuous, not a phase completed before the first
question. Do not turn the expert into a search engine for recoverable history.

Return with what the evidence establishes and narrow the remaining uncertainty.
Drop questions that the investigation answered instead of asking the expert to
repeat the explanation. An expert's uncertainty is useful routing information,
not an automatic reason to ask someone else or immediately demand an example.
Research between turns when it is likely to save expert effort, not after every
sentence or as an excuse for an unbounded exploration.

Then choose any remaining follow-up from the unresolved knowledge gap:

- If a rule is intentional: seek a distinguishing example or exception.
- If behavior is accidental: clarify the intended boundary; do not infer approval
  to change public behavior or production code.
- If an answer is abstract: ask for a real host scenario or a concrete failure.
- If an answer depends on another concept: investigate or ask about that concept
  before returning to dependent questions.
- If the expert is unsure: record an open question and identify evidence or an
  appropriate decision-maker; do not pressure them into a definitive answer.
- If the expert points to another owner or historical change: follow that lead
  first, distinguish what it resolves from what remains open, and do not ask the
  same expert to speculate on the other owner's intent.

Accept corrections, redirection, skipping, and stopping. Do not repeat a declined
question or bundle several independent follow-ups into one nominal question.
Accept a concise rationale when it settles the uncertainty; do not manufacture
follow-ups just to obtain a longer answer or a counterexample for every rule.

## 4. Check interpretation, not just transcription

Periodically, at a natural topic boundary, show a short proposed invariant or
documentation paragraph for confirmation. Mark any inference separately from
what the expert actually stated. Do not treat silence as confirmation, and do
not require confirmation after every sentence.

Keep current behavior, intended contract, rationale, and future aspirations
separate. If an answer conflicts with source, tests, another authoritative
answer, or existing documentation, show the specific discrepancy and ask for
resolution. Do not silently choose a side or update code/expected results.
Record an unresolved discrepancy explicitly if it cannot be settled.

Treat each confirmed answer as a testable claim and check it against the code
before publishing it, and use the check to look for bugs and for inconsistencies
between parts of the code:

- Compare sibling consumers of the same contract. When several visitors,
  backends, overloads, or feature modes handle one construct, confirm that they
  agree. A node the producer emits but one consumer rejects, ignores, or only
  partially walks is a finding.
- Check that a stated guarantee holds at every producer and consumer, including
  the paths that skip the mechanism (for example "returns child unchanged when no
  coercion applies"), rather than only the common path.
- Check the rarely used configurations (legacy feature flags, host options),
  since an invariant stated for the default mode may not hold there.
- Reproduce a suspected problem with the smallest focused probe (a runtime
  script, or a temporary test case that you revert) before calling it a bug.
  Report the exact input and raw output, and say which mode it occurs in.
- Separate three outcomes: a confirmed defect, an inconsistency whose intent is
  unknown, and a mismatch that is only unreachable or latent. Do not fix code,
  change expected results, or edit production behavior because of a finding.
  Record it as an open question or report it to the expert and maintainers, and
  document the current behavior accurately in the meantime.
- A mismatch between an expert's statement and the code is a question for the
  expert, not a silent correction in either direction.

Keep the answer's scope intact. A pragmatic host/API convenience does not
automatically establish a language-wide semantic rule. Likewise, an example
about one implementation is not a guarantee about every subtype or backend.

Record who/what established a decision using available, appropriate references
and the date when useful. Never invent expert attribution or store interview
answers in personal memory. Follow repository policy for sensitive information;
do not place secrets, confidential scenarios, or raw interview transcripts in
committed documentation. A code comment reporting intended behavior is not
independent confirmation that the implementation enforces it.

## 5. Choose the right home for confirmed knowledge

Do not assume every answer belongs in a Markdown file. Choose the smallest
appropriate scope where a maintainer or caller will encounter the rule:

- Method-specific contracts, exceptions, and concise local rationale belong in
  API/XML documentation or a nearby code comment, following repository conventions.
- Cross-file invariants, architectural rationale, and walkthroughs belong in a
  nearby implementation guide.
- Truly repository-wide policies belong in central contributor guidance.
- Observable behavior belongs in tests as well as documentation. Add focused
  coverage within the authorized task scope; do not rewrite established expected
  behavior or start feature-defining tests without any required semantic approval.

Keep one authoritative explanation of each rule. Link from broader guides rather
than duplicating detailed method contracts. Documentation-only comment edits are
distinct from behavioral changes; do not broaden a documentation task into an
implementation change.

Prefer the nearest existing implementation guide over another overlapping file.
Preserve unrelated work and keep shared rules in one place. Draft the precise
wording for expert confirmation before publishing new interview-derived claims;
write only within the user's authorized scope. Do not change production behavior,
public API signatures, or behavioral tests just because the interview reveals an
issue.

For each important conclusion, capture the relevant subset of:

- **Invariant:** what must remain true, and where the rule applies.
- **Rationale:** the problem it prevents or the alternative it rules out.
- **Example/counterexample:** a concrete formula, API interaction, or host scenario.
- **Change guidance:** affected producers/consumers and tempting-but-wrong fixes.
- **Evidence:** source paths, existing tests, authoritative discussion, or confirmed
  expert explanation. Distinguish a proposed test from an executed/existing test.
- **Open question:** an unresolved limitation, contradiction, or coverage gap.

Use only the sections that add value. Do not publish a transcript, question bank,
generic architecture essay, or unsupported universal claim as implementation
documentation. Prefer stable source/member references over brittle line numbers.
Link to test coverage rather than suggesting that documentation replaces tests.

Verify local links and executable examples where feasible and proportionate.
Report which examples were not verified rather than implying execution. Use
existing documentation checks when present; do not install unrelated tooling.

## Completion and handoff

Stop when the requested budget is reached, the expert stops, or the important
contracts can be explained with actionable examples and remaining uncertainties
are explicitly separated. Do not keep interviewing to reach a question count.

Leave a concise handoff: confirmed conclusions, documentation written or awaiting
confirmation, open questions, and useful evidence still needed. Include an
assumptions ledger: each thing you inferred, or relied on, that the expert never
stated or confirmed, so nothing is silently treated as established. If the
frontier is empty, say so; otherwise list the open frontier questions. If the user
is pausing, make resumption possible without requiring the same answers again.
Evaluate the interview by decisions clarified and incorrect changes prevented,
not the number of questions, answers, or Markdown lines produced.

## Improve the method during trials

When a trial reveals avoidable expert effort, a misleading question, or a missed
evidence source, make a small improvement to the relevant instruction when skill
editing is authorized. Do not rewrite the skill after every answer. Keep domain
answers in the implementation documentation, not in this reusable method, and
distinguish a promising improvement from one demonstrated to help in later use.
