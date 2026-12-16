const menu=document.querySelector('.mobile')
menu.addEventListener('click',e=>{if(e.target.closest('a')) menu.open=false})
document.addEventListener('keydown',e=>{if(e.key==='Escape'&&menu.open){menu.open=false;menu.querySelector('summary').focus()}})
const demo=document.querySelector('.demo')
if(demo){
 demo.hidden=false
 const cases=[["Delivery","Which day should we deliver?","Friday","The courier can offer the selected slot."],["Insurance","How would you like to proceed?","Request more information","The insurer can prepare more information."],["Pizza shop","Which topping should replace the olives?","Mushrooms","The shop can check whether mushrooms are available."]]
 function update(){
  const [,q,a,ok]=cases[document.querySelector('#service').value]
  const method=Number(demo.querySelector(':checked[type=radio]').value)
  const text=(id,s)=>document.getElementById(id).textContent=s
  text('question',q)
  text('answer',a)
  text('outcome',method?'Doesn’t meet the example policy':'Meets the example policy')
  text('reason',[ok,'A delegate chose this answer. The service needs a reply from the person it asked.','A rule chose this answer. The service needs a reply from the person it asked.'][method])
  demo.classList.toggle('pending',!!method)
 }
 demo.addEventListener('change',update)
 update()
}
