export function homepage({ full, eyebrow, go, origin }) {
  const hero = `<div class="frame hero">
  <section>${eyebrow(full)}
    <h1>The open protocol<br>for <em>human<br>participation.</em></h1>
    <p class="lead">AI agents can use websites and apps on your behalf. How can you still take part in the decisions that matter to you?</p>
    <p class="lead">OHPP gives services a common way to ask and check a signed record of the answer and how it came back.</p>
    <div class="actions">${go('#why', 'Why OHPP exists', 'primary')}${go('roadmap.html', 'Explore the roadmap')}</div>
  </section>
  <img class="signal" src="assets/signal.svg" width="620" height="580" alt="">
</div>`

  const why = `<section id="why" class="night">
  <div class="frame block split">
    <div>${eyebrow('Why OHPP exists')}
      <h2>When does a service <em>need your answer?</em></h2>
      <p class="lead">For much of the web’s history, it was reasonable to assume that the person who signed in was also the person filling in the form and clicking the button.</p>
    </div>
    <div>
      <p class="lead">Now you can give an AI agent a goal. It can use a computer, navigate websites and work across accounts you’ve given it access to. You might never see the screen where a decision gets made.</p>
      <p class="lead">A service can check the agent’s permission to act for you. Even a perfectly valid access token leaves a question open. <strong>Did you take part in this decision?</strong></p>
    </div>
  </div>
</section>`

  const idea = `<section class="frame block split" id="idea">
  <div>${eyebrow('Our vision')}
    <h2>Give agents more to do. <em>Keep people in the decisions that matter.</em></h2>
  </div>
  <div>
    <p class="lead">We believe asking an agent to get something done will become a normal way to use the internet. We want to help build that future. You should be able to hand off a task and still have a say when it counts.</p>
    <p class="lead">An open protocol is a set of rules anyone can build into their software. With OHPP, a service sends a question through a provider you choose. Use a compatible app to answer yourself, or use rules and delegation where available.</p>
    <p class="lead">The provider signs a record of the answer and reports how it came back. Did you reply directly? Did someone you appointed respond? Did a rule you set handle it? A signature alone can’t tell whether you were there. The service checks the evidence and decides whether to continue.</p>
  </div>
</section>`

  const benefits = `<section id="benefits" class="wash">
  <div class="frame block">
    ${eyebrow('Who benefits')}<h2>What changes <em>for you?</em></h2>
    <div class="benefits">
      <article><h3>People</h3>
        <p>Choose where questions reach you and which to answer yourself. The reference Portal lets you save an automatic answer, require your enrolled device or delegate an eligible question.</p>
        ${go('start.html#try-participation-choices-with-marketplace', 'Try participation choices')}
      </article>
      <article><h3>SaaS providers</h3>
        <p>Decide which steps can run automatically and when your service needs a direct answer. Set the evidence you’ll accept and pause the task if it falls short, even when an agent is operating the account.</p>
      </article>
      <article><h3>AI providers</h3>
        <p>Let agents handle longer tasks while services bring people in at key moments. A record of who was asked and how the answer came back helps distinguish the agent’s work from decisions reserved for a person. The record can help clarify responsibility. It cannot decide legal liability.</p>
      </article>
      <article><h3>Teams and auditors</h3>
        <p>Keep the original question, signed reply and the service’s record of what happened next. Together they help you trace a decision, check the evidence and investigate a dispute.</p>
      </article>
      <article><h3>App and provider builders</h3>
        <p>Build one participation app for unrelated services. A common exchange lets providers compete on privacy, accessibility and how well they help people manage requests.</p>
      </article>
    </div>
    ${go('#delivery', 'See an example')}
  </div>
</section>`

  const delivery = `<section id="delivery" class="night"><div class="frame block split"><div>${eyebrow('An example')}<h2>Who chose Friday?</h2><p class="lead">You give an agent permission to arrange a delivery. Later, the courier needs to change the date. A standing rule could pick Friday while you sleep.</p><p class="lead">The courier can keep its existing sign-in and use OHPP to ask you about this new choice.</p>${go('#examples', 'Compare three ways to answer')}</div>
<ol class="timeline">${[
    ['09:00', 'You give the agent access', 'The agent can arrange the delivery.'],
    ['12:00', 'The courier offers a new date', 'The courier asks you through your participation provider.'],
    [
      '12:05',
      'You choose Friday',
      'The courier checks the signed response, then checks the slot is still available.',
    ],
  ]
    .map(
      ([time, title, desc]) =>
        `<li><time>${time}</time><div><strong>${title}</strong><p>${desc}</p></div></li>`,
    )
    .join('')}</ol></div></section>`
  const how = `<section id="how" class="frame block">${eyebrow('How it works')}<h2>One question. <em>Three roles.</em></h2>
<p class="lead roomy">Link your account at a service to a participation provider you choose. The service can then ask a question and check the reply. Different organisations can perform each role.</p>
<div class="roles">${[
    [
      'Requester',
      'Asks the question',
      'The courier offers the available dates. It checks the signed reply and decides whether to book the slot.',
    ],
    [
      'Resolver',
      'Routes the request',
      'Your participation provider delivers the question and returns a signed record to the requester.',
    ],
    [
      'Attester',
      'Collects the answer',
      'A compatible client presents the question and collects your answer. The provider can include evidence that an enrolled device key signed it.',
    ],
  ]
    .map(
      ([name, verb, desc], i) =>
        `<article><div class="micro">0${i + 1} &nbsp; / &nbsp; ${verb}</div><h3>${name}</h3><p>${desc}</p></article>`,
    )
    .join('')}</div>
<div class="boundary"><p><b>What’s open?</b> OHPP standardises the exchange between Requester and Resolver. Each provider chooses how to connect to its clients. Switching providers may require relinking your accounts.</p>${go('ceremonies.html', 'Follow the messages')}</div></section>`
  const scenarios = [
    ['Delivery', 'Which day should we deliver?', 'Friday', 'The courier can offer the selected slot.'],
    [
      'Insurance',
      'How would you like to proceed?',
      'Request more information',
      'The insurer can prepare more information.',
    ],
    [
      'Pizza shop',
      'Which topping should replace the olives?',
      'Mushrooms',
      'The shop can check whether mushrooms are available.',
    ],
  ]
  const methods = ['Direct', 'Delegated', 'Automated']
  const examples = `<section class="wash" id="examples"><div class="frame block split"><div>${eyebrow('Interactive example')}<h2>Same answer.<br><em>Different evidence.</em></h2>
<p class="lead">The courier needs a direct answer from you. Compare what happens when you, a delegate or a rule choose the same day. Then try the same policy at another service.</p>
<p class="aside"><strong>What can a service verify?</strong> A valid signature shows which key signed which bytes. The signed record reports how the answer was obtained. Neither alone establishes a person’s identity, presence, intent or understanding.</p>
${go('messages.html#resolution-methods', 'Compare response methods')}</div>
<div class="demo" hidden><label class="micro" for="service">Example service</label><select id="service">${scenarios.map(([name, question, answer, result], i) => `<option value="${i}" data-question="${question}" data-answer="${answer}" data-result="${result}">${name}</option>`).join('')}</select>
<div class="qa" aria-live="polite"><h3 id="question">${scenarios[0][1]}</h3><p id="answer">${scenarios[0][2]}</p></div>
<fieldset><legend class="micro">Response method</legend><div class="switch">${methods.map((m, i) => `<label><input type="radio" name="method" value="${i}" ${i === 0 ? 'checked' : ''}><span>${m}</span></label>`).join('')}</div></fieldset>
<div class="result" role="status"><strong id="outcome">Meets the example policy</strong><p id="reason">${scenarios[0][3]}</p></div><small>Illustration only. The direct reply assumes all required evidence checks pass. No request is sent or signed.</small></div><noscript><div class="demo"><h3>Which day should we deliver?</h3><p>Friday meets this example policy if you answer directly and the evidence checks pass. A delegate or rule choosing Friday would fail that same policy.</p></div></noscript></div></section>`
  const proof = `<section class="wash"><div class="frame block">
${eyebrow('Reference implementation')}<h2>What works <em>today?</em></h2>
<div class="proof-results">
<article><h3>When an agent has to wait</h3><p>Run the same order twice. Once you link OHPP, Pizza waits for your reply before the scripted agent can finish. See the decision in your browser.</p>
${go('start.html#watch-an-agent-wait-for-you', 'Try the order demo')}</article>
<article><h3>One iPhone, two services</h3><p>One person used the same app for seven steps of a pizza order and a decision about an insurance claim. All eight signed replies verified against the same enrolled key.</p>
${go(origin + 'README.md#what-works-today', 'Read the iPhone results')}</article>
<article><h3>Choose who answers</h3><p>You can switch providers by relinking a service. Or stay with yours and delegate one question to someone on another provider. The service can check both providers’ signatures and see that a delegate answered.</p>
${go('https://github.com/ohpp-org/world/blob/main/demo/interop/README.md#delegate-across-providers', 'Try delegation across providers')}</article>
</div>${go('roadmap.html', 'See the full roadmap')}</div></section>`
  const finish = `<section class="frame block split"><div>${eyebrow('For developers')}<h2>Build with <em>OHPP.</em></h2><p class="lead">Implement the open specification independently or try a signed exchange in a local browser. The reference system is one implementation. The 1.0 specification is still in development.</p></div>
<div class="directory">${go('specification.html', 'Read the specification') + go('start.html', 'Run a local example') + go('https://github.com/ohpp-org/world/blob/main/demo/world.md', 'Try OHPP World with an email and password') + go('conformance.html', 'Test your implementation') + go(origin + 'docs/06-getting-started/02-integrate-requester.md', 'Integrate a requester') + go(origin + 'docs/06-getting-started/04-faq.md', 'Read the FAQ')}</div></section>`
  return hero + why + idea + benefits + delivery + examples + how + proof + finish
}
