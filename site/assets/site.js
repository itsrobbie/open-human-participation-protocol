const menu = document.querySelector('.mobile')
menu.addEventListener('click', (e) => {
  if (e.target.closest('a')) menu.open = false
})
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && menu.open) {
    menu.open = false
    menu.querySelector('summary').focus()
  }
})
const demo = document.querySelector('.demo')
if (demo) {
  demo.hidden = false
  function update() {
    const {
      question: q,
      answer: a,
      result: ok,
    } = document.querySelector('#service').selectedOptions[0].dataset
    const method = Number(demo.querySelector(':checked[type=radio]').value)
    const text = (id, s) => (document.getElementById(id).textContent = s)
    text('question', q)
    text('answer', a)
    text('outcome', method ? 'Doesn’t meet the example policy' : 'Meets the example policy')
    text(
      'reason',
      [
        ok,
        'A delegate chose this answer. The service needs a reply from the person it asked.',
        'A rule chose this answer. The service needs a reply from the person it asked.',
      ][method],
    )
    demo.classList.toggle('pending', !!method)
  }
  demo.addEventListener('change', update)
  update()
}
