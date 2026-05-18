Process the design documents

 doc\sync_system_architecture_v2.md 
 doc\sync_system_detailed_design.md 
 doc\test_framework_architecture.md
 doc\sync_system_tests_detailed_design.md

according to .guides\Design-From-Talk.md  guide.

do not create new design documents, use the existing ones, create just TASK-DETAIL.md and TASK-TRACKER.md.

Follow the phases 1 - 11 from the doc\sync_system_detailed_design.md.
Integrate the test framework development and integration test cases implementation from doc\sync_system_tests_detailed_design.md
to each phase's tasks.
Note that the test design might be extending the basic design (support for test features like new test-only API endpoints
for better control and diagnostics during tests, time control via TimeProvider etc.), pls make sure the tasks cover that.

The phase success conditions needs to be extended by that all phases's integration tests are passing.

Create tasks for each phase, put them into a single shared TASK-DETAIL and TASK-TRACKER file.


Generate tasks for one phase at a time by delegating to a development subagent, use model Claude Sonnet 4.6;
Tell him the context (architecture, previous phase) so he knows what he is designing;
he should continue adding task to the shared TASK-DETAILS and TASK-TRACKER.
if subagent is done with one phase, you move to next phase and repeat this delegating process until all 11 phases are covered.

At the end of each phase, do not forget to continue by delegating the next phase to another subagent using model Claude Sonnet 4.6.

Reference the individual design phase documents (phase1.md - phase11.md and corresponding test desing documents) from the tasks,
do not duplicate information to the tasks if they can be referenced.

Similarly reference the architecture documents
 - doc\sync_system_architecture_v2.md
 - doc\test_framework_architecture.md
wherever needed, no duplication.


